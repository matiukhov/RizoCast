using System;
using System.Collections.Generic;
using OpenCvSharp;

namespace RizoCast.MediaCore.Source.Confidentiality;

/// <summary>
/// CPU face-detector abstraction for confidentiality mode (ADR-0035 §Decision 4). Two impls ship:
/// <see cref="YuNetFaceDetector"/> (default DNN) and <see cref="HaarFaceDetector"/> (frontal-only fallback);
/// the seam lets the producer pick a backend from config without <see cref="FaceBlurProcessor"/> knowing which.
///
/// <para>
/// Constructed once per producer open (model load is expensive), called once per detect-frame on a downscaled
/// copy. Stateless across calls (held-box/margin/cadence lives in <see cref="FaceBlurProcessor"/>); own native
/// resources (<see cref="IDisposable"/>).
/// </para>
///
/// <para>
/// <b>Not thread-safe.</b> Called serially from the <see cref="FaceBlurBridge"/> appsink thread; no impl guards
/// concurrent calls. See <see href="../../../docs/adr/0035-source-confidentiality-face-blur.md">ADR-0035</see>.
/// </para>
/// </summary>
internal interface IFaceDetector : IDisposable
{
    /// <summary>
    /// Detect faces in a BGR image. Returns boxes in <paramref name="bgr"/>'s pixel space
    /// (the caller passes a downscaled detect-copy and scales results back up).
    /// </summary>
    /// <param name="bgr">8-bit 3-channel BGR image (<c>CV_8UC3</c>). Must not be disposed during the call.</param>
    /// <param name="scoreThreshold">
    /// Minimum confidence in <c>[0,1]</c> for a detection to be returned. Honoured by score-bearing
    /// backends (YuNet); ignored by <see cref="HaarFaceDetector"/>, which has no per-detection score.
    /// </param>
    /// <returns>Zero or more faces. Never <c>null</c>; an empty list means "no faces this frame".</returns>
    IReadOnlyList<DetectedFace> Detect(Mat bgr, float scoreThreshold);
}
