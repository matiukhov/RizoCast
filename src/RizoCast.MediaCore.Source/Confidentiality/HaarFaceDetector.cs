using System;
using System.Collections.Generic;
using OpenCvSharp;
using RizoCast.Contracts.Errors;

namespace RizoCast.MediaCore.Source.Confidentiality;

/// <summary>
/// Fallback <see cref="IFaceDetector"/>: a Haar cascade via <see cref="CascadeClassifier"/>
/// (<c>haarcascade_frontalface_default.xml</c>). Frontal-faces-only with more false positives than
/// YuNet, but tiny and dependency-light — the option when the YuNet model cannot ship or an
/// operator wants the lighter backend (<see cref="RizoCast.Contracts.Source.FaceDetector.Haar"/>,
/// <see href="../../../docs/adr/0035-source-confidentiality-face-blur.md">ADR-0035</see> §Decision 4).
///
/// <para>Owns the native <see cref="CascadeClassifier"/>; disposed by the bridge that constructs it.</para>
/// </summary>
internal sealed class HaarFaceDetector : IFaceDetector
{
    /// <summary>Pyramid scale step for <c>DetectMultiScale</c>. 1.25 trades a little recall for speed vs the 1.1 default — acceptable for a best-effort fallback (ADR-0035 §Consequences).</summary>
    private const double ScaleFactor = 1.25;

    /// <summary>Min neighbour votes to keep a detection. 3 is the OpenCV cascade-tutorial default; higher cuts false positives at the cost of recall.</summary>
    private const int MinNeighbors = 3;

    /// <summary>Smallest face (px) considered — boxes below this are ignored. 30 px on the downscaled detect-copy filters speckle while still catching a presenter-sized face.</summary>
    private static readonly Size MinFaceSize = new(30, 30);

    private readonly CascadeClassifier _cascade;

    /// <param name="cascadeXmlPath">Absolute path to the Haar cascade XML. Existence is verified by <see cref="FaceDetectorFactory"/>; this ctor loads it and fails fast if the file is present but not a valid cascade.</param>
    /// <exception cref="InvalidOperationException">The file did not parse into a usable cascade (<see cref="ErrorCodes.PipelineBuildFailed"/>).</exception>
    public HaarFaceDetector(string cascadeXmlPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(cascadeXmlPath);
        _cascade = new CascadeClassifier(cascadeXmlPath);
        // The ctor leaves the classifier empty (no throw) on a bad/empty file. Check explicitly so
        // a corrupt asset fails loudly rather than silently detecting nothing (§Fail fast).
        if (_cascade.Empty())
        {
            throw new InvalidOperationException(
                $"Haar cascade at '{cascadeXmlPath}' loaded empty — file present but not a valid cascade. ({ErrorCodes.PipelineBuildFailed})");
        }
    }

    /// <inheritdoc />
    /// <remarks>The <paramref name="scoreThreshold"/> parameter is ignored — Haar produces no per-detection score; every returned face reports <c>1.0</c>.</remarks>
    public IReadOnlyList<DetectedFace> Detect(Mat bgr, float scoreThreshold)
    {
        ArgumentNullException.ThrowIfNull(bgr);
        // Haar runs on a single grayscale plane.
        using var gray = bgr.CvtColor(ColorConversionCodes.BGR2GRAY);
        var rects = _cascade.DetectMultiScale(gray, ScaleFactor, MinNeighbors, HaarDetectionTypes.ScaleImage, MinFaceSize);
        if (rects.Length == 0)
        {
            return Array.Empty<DetectedFace>();
        }
        var list = new List<DetectedFace>(rects.Length);
        foreach (var r in rects)
        {
            list.Add(new DetectedFace(r, 1.0f));
        }
        return list;
    }

    /// <inheritdoc />
    public void Dispose() => _cascade.Dispose();
}
