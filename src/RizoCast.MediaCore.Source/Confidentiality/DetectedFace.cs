using OpenCvSharp;

namespace RizoCast.MediaCore.Source.Confidentiality;

/// <summary>
/// One detected face — bounding box + confidence score, in the pixel space of the <see cref="Mat"/> passed to
/// <see cref="IFaceDetector.Detect"/> (the downscaled detect-copy, NOT the full frame); <see cref="FaceBlurProcessor"/>
/// scales the box up and expands it by the margin before blurring. A <c>readonly record struct</c> to keep these
/// tiny per-frame values off the heap (no GC churn on the capture-fps hot path; ADR-0035 §Consequences).
/// See <see href="../../../docs/adr/0035-source-confidentiality-face-blur.md">ADR-0035</see>.
/// </summary>
/// <param name="Box">Bounding box in the detect-image pixel space (top-left origin).</param>
/// <param name="Score">
/// Detector confidence in <c>[0,1]</c>. YuNet returns a real score; the Haar fallback has no
/// score and reports <c>1.0</c> (every Haar hit is already past the cascade's internal accept
/// gate, so it is treated as fully confident — <see cref="HaarFaceDetector"/>).
/// </param>
internal readonly record struct DetectedFace(Rect Box, float Score);
