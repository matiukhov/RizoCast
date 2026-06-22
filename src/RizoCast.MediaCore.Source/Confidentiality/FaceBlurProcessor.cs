using System;
using System.Collections.Generic;
using OpenCvSharp;
using RizoCast.Contracts.Source;

namespace RizoCast.MediaCore.Source.Confidentiality;

/// <summary>
/// Face-blur strategy, isolated from GStreamer plumbing: given a full-resolution BGR frame it
/// detects faces on a downscaled copy every Nth frame, holds the last boxes between detect frames,
/// expands them by a margin, and obscures each region in place. The single home of the
/// <see href="../../../docs/adr/0035-source-confidentiality-face-blur.md">ADR-0035</see>
/// "detect-on-downscale + hold + margin + blur" decision.
///
/// <para>
/// <b>Pure (Mat → Mat).</b> No appsink/appsrc, buffers, or timing — that is
/// <see cref="FaceBlurBridge"/>'s job. <b>Borrows the detector</b>: the <see cref="IFaceDetector"/>
/// is owned and disposed by the bridge; this type only calls into it. <b>Not thread-safe</b> — the
/// bridge invokes <see cref="Process"/> serially from one appsink streaming thread.
/// </para>
/// </summary>
internal sealed class FaceBlurProcessor
{
    private readonly IFaceDetector _detector;
    private readonly ConfidentialityConfig _cfg;

    /// <summary>Last detection result, already scaled to full-res + margin-expanded. Held (re-applied) on every frame until the next detect frame replaces it.</summary>
    private IReadOnlyList<Rect> _held = Array.Empty<Rect>();

    /// <summary>Monotonic frame counter driving the detect-every-Nth-frame cadence. Wraps harmlessly at <see cref="long.MaxValue"/> (decades at any frame rate).</summary>
    private long _frame;

    /// <param name="detector">Face detector to call on detect frames. Lifetime owned by the caller (the bridge); not disposed here.</param>
    /// <param name="cfg">Confidentiality knobs (cadence, downscale width, margin, method, kernel, score threshold).</param>
    public FaceBlurProcessor(IFaceDetector detector, ConfidentialityConfig cfg)
    {
        ArgumentNullException.ThrowIfNull(detector);
        ArgumentNullException.ThrowIfNull(cfg);
        _detector = detector;
        _cfg = cfg;
    }

    /// <summary>
    /// Detect (every Nth frame) and obscure faces in <paramref name="frame"/> in place. On
    /// non-detect frames the most recent boxes are re-applied (hold) so blur stays continuous in
    /// the presenter scenario where heads barely move between detections (ADR-0035 §Decision).
    /// </summary>
    /// <param name="frame">
    /// Full-resolution BGR frame (<c>CV_8UC3</c>), a writable view over the GStreamer buffer
    /// bytes. Mutated in place. An empty Mat is a no-op.
    /// </param>
    public void Process(Mat frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.Empty())
        {
            return;
        }

        // Detect on frame 0, N, 2N, … and hold in between. Max(1,…) guards a misconfigured
        // DetectEveryNFrames<=1 (ADR-0010 — operator values aren't validated at save time).
        var cadence = Math.Max(1, _cfg.DetectEveryNFrames);
        if (_frame++ % cadence == 0)
        {
            _held = DetectScaled(frame);
        }

        if (_held.Count == 0)
        {
            return;
        }

        // Downscale each face ROI to coarse ~cellPx-wide cells, then upscale back: O(roi) cheap
        // (independent of strength) and far stronger than a fixed Gaussian kernel. Bigger KernelSize
        // ⇒ bigger cells ⇒ fewer cells across the face ⇒ stronger obscuring. The two methods differ
        // only in upscale interpolation: Gaussian = LINEAR (smooth smear), Pixelate = NEAREST (mosaic).
        var cellPx = Math.Max(2, _cfg.KernelSize);
        foreach (var box in _held)
        {
            // Boxes are already clamped to the frame by Expand, but a fully-clamped-away box
            // (face at the very edge) can be zero-area — skip rather than let the ROI ctor throw.
            if (box.Width <= 0 || box.Height <= 0)
            {
                continue;
            }

            // new Mat(frame, box) is a header over the same pixels (no copy) — writing the ROI
            // writes straight back into the frame buffer.
            using var roi = new Mat(frame, box);
            // Cells per axis (>= 1); fewer cells = stronger.
            var cols = Math.Max(1, roi.Width / cellPx);
            var rows = Math.Max(1, roi.Height / cellPx);
            // Shrink with INTER_AREA (best downscale quality), then blow back up.
            using var small = roi.Resize(new Size(cols, rows), 0, 0, InterpolationFlags.Area);
            var upscale = _cfg.Method == BlurMethod.Pixelate
                ? InterpolationFlags.Nearest
                : InterpolationFlags.Linear;
            using var big = small.Resize(new Size(roi.Width, roi.Height), 0, 0, upscale);
            big.CopyTo(roi);
        }
    }

    /// <summary>
    /// Run the detector on a downscaled copy of <paramref name="frame"/> and return the hits
    /// scaled back to full-resolution and margin-expanded. Empty result clears the held boxes
    /// (faces that have left the frame stop being blurred at the next detect frame).
    /// </summary>
    private IReadOnlyList<Rect> DetectScaled(Mat frame)
    {
        // Detect on a width-capped copy — the dominant cost saver. Height follows source aspect
        // ratio so boxes scale back uniformly.
        var dw = Math.Min(_cfg.DownscaleWidth, frame.Width);
        if (dw < 1)
        {
            dw = frame.Width;
        }
        var dh = (int)Math.Round(frame.Height * (dw / (double)frame.Width));
        if (dh < 1)
        {
            dh = 1;
        }

        using var small = frame.Resize(new Size(dw, dh), 0, 0, InterpolationFlags.Linear);
        var sx = frame.Width / (double)dw;
        var sy = frame.Height / (double)dh;

        var faces = _detector.Detect(small, _cfg.ConfidenceThreshold);
        if (faces.Count == 0)
        {
            return Array.Empty<Rect>();
        }

        var frameSize = new Size(frame.Width, frame.Height);
        var result = new List<Rect>(faces.Count);
        foreach (var f in faces)
        {
            var expanded = Expand(Scale(f.Box, sx, sy), _cfg.MarginPercent, frameSize);
            if (expanded.Width > 0 && expanded.Height > 0)
            {
                result.Add(expanded);
            }
        }
        return result;
    }

    /// <summary>Scale a detect-space box back to full-resolution coordinates.</summary>
    private static Rect Scale(Rect box, double sx, double sy) => new(
        (int)Math.Round(box.X * sx),
        (int)Math.Round(box.Y * sy),
        (int)Math.Round(box.Width * sx),
        (int)Math.Round(box.Height * sy));

    /// <summary>
    /// Grow <paramref name="box"/> by <paramref name="marginPercent"/> per side and clamp the
    /// result to <paramref name="frameSize"/>. The margin covers the detector's tight crop plus
    /// small head drift between detect frames; clamping keeps the box a valid ROI for the
    /// <c>new Mat(frame, box)</c> constructor.
    /// </summary>
    internal static Rect Expand(Rect box, float marginPercent, Size frameSize)
    {
        var dx = (int)Math.Round(box.Width * (double)marginPercent);
        var dy = (int)Math.Round(box.Height * (double)marginPercent);
        var x = box.X - dx;
        var y = box.Y - dy;
        var w = box.Width + (2 * dx);
        var h = box.Height + (2 * dy);

        // Clamp top-left into the frame, shrinking width/height by the overshoot so the box
        // stays anchored to the visible region.
        if (x < 0)
        {
            w += x;
            x = 0;
        }
        if (y < 0)
        {
            h += y;
            y = 0;
        }
        if (x + w > frameSize.Width)
        {
            w = frameSize.Width - x;
        }
        if (y + h > frameSize.Height)
        {
            h = frameSize.Height - y;
        }
        if (w < 0)
        {
            w = 0;
        }
        if (h < 0)
        {
            h = 0;
        }
        return new Rect(x, y, w, h);
    }
}
