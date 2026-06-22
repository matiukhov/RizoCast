using System;
using System.Collections.Generic;
using OpenCvSharp;

namespace RizoCast.MediaCore.Source.Confidentiality;

/// <summary>
/// Default <see cref="IFaceDetector"/>: the YuNet compact DNN via <see cref="FaceDetectorYN"/>
/// (OpenCV Zoo <c>face_detection_yunet_2023mar.onnx</c>, MIT). Better recall on rotated/partial
/// faces than the Haar fallback at a few ms per frame on a downscaled input — see
/// <see href="../../../docs/adr/0035-source-confidentiality-face-blur.md">ADR-0035</see> §Decision 4.
///
/// <para>
/// <b>Input-size coupling.</b> The OpenCvSharp binding of <see cref="FaceDetectorYN"/> has no
/// <c>SetInputSize</c>, so network input dimensions are fixed at <see cref="FaceDetectorYN.Create"/>
/// time and the image handed to <see cref="Detect"/> must match. The downscale size is constant for
/// a session, so the detector is created lazily on the first <see cref="Detect"/> at the actual
/// image size and recreated only if the size ever changes (defensive).
/// </para>
///
/// <para>Owns the native <see cref="FaceDetectorYN"/>; disposed by the bridge that constructs it.</para>
/// </summary>
internal sealed class YuNetFaceDetector : IFaceDetector
{
    /// <summary>NMS IoU threshold passed to <see cref="FaceDetectorYN.Create"/>. 0.3 is the OpenCV face-detection tutorial default; faces rarely overlap so the exact value is non-critical.</summary>
    private const float NmsThreshold = 0.3f;

    /// <summary>Max detections kept before NMS (<c>top_k</c>). 50 is far above any plausible in-frame face count for the presenter scenario; bounds the output Mat size.</summary>
    private const int TopK = 50;

    private readonly string _modelPath;
    private readonly float _scoreThreshold;

    private FaceDetectorYN? _det;
    private Size _detInputSize;

    /// <param name="modelPath">Absolute path to the YuNet ONNX model. Existence is verified by <see cref="FaceDetectorFactory"/> before construction; this ctor does not touch the file (the model loads lazily at first <see cref="Detect"/>).</param>
    /// <param name="scoreThreshold">YuNet score threshold in <c>[0,1]</c> baked into the network at create time and re-applied per detection.</param>
    public YuNetFaceDetector(string modelPath, float scoreThreshold)
    {
        ArgumentException.ThrowIfNullOrEmpty(modelPath);
        _modelPath = modelPath;
        _scoreThreshold = scoreThreshold;
    }

    /// <inheritdoc />
    public IReadOnlyList<DetectedFace> Detect(Mat bgr, float scoreThreshold)
    {
        ArgumentNullException.ThrowIfNull(bgr);
        EnsureDetector(bgr.Width, bgr.Height);

        // Detect populates `faces` as an N×15 CV_32F Mat: cols 0..3 = x,y,w,h, 4..13 = five
        // landmarks, 14 = score. Return status is unused — row count is the detection count.
        using var faces = new Mat();
        _det!.Detect(bgr, faces);
        if (faces.Empty() || faces.Rows == 0)
        {
            return Array.Empty<DetectedFace>();
        }

        // Cache Rows once — each access is a native P/Invoke (OCVS002); the row count is
        // stable for the lifetime of this detection result.
        var rowCount = faces.Rows;
        var list = new List<DetectedFace>(rowCount);
        for (var i = 0; i < rowCount; i++)
        {
            var score = faces.At<float>(i, 14);
            if (score < scoreThreshold)
            {
                continue;
            }
            var box = new Rect(
                (int)faces.At<float>(i, 0),
                (int)faces.At<float>(i, 1),
                (int)faces.At<float>(i, 2),
                (int)faces.At<float>(i, 3));
            list.Add(new DetectedFace(box, score));
        }
        return list;
    }

    /// <summary>
    /// Create the <see cref="FaceDetectorYN"/> if absent or if the requested input size differs.
    /// Backend/Target are <c>default</c> (default backend / CPU target) — CPU-first per ADR-0035.
    /// A bad model path surfaces here via the native loader throwing (pre-empted by the factory's
    /// existence check).
    /// </summary>
    private void EnsureDetector(int width, int height)
    {
        if (_det is not null && _detInputSize.Width == width && _detInputSize.Height == height)
        {
            return;
        }
        _det?.Dispose();
        _det = FaceDetectorYN.Create(
            _modelPath,
            string.Empty,
            new Size(width, height),
            _scoreThreshold,
            NmsThreshold,
            TopK,
            default,
            default);
        _detInputSize = new Size(width, height);
    }

    /// <inheritdoc />
    public void Dispose() => _det?.Dispose();
}
