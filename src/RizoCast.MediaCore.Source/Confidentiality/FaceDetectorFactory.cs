using System;
using System.IO;
using RizoCast.Contracts.Errors;
using RizoCast.Contracts.Source;

namespace RizoCast.MediaCore.Source.Confidentiality;

/// <summary>
/// Resolves the model asset for the configured <see cref="FaceDetector"/> backend and constructs the matching
/// <see cref="IFaceDetector"/>, failing fast (no silent disable) when the asset is missing. Models ship beside
/// the executable under <c>{AppContext.BaseDirectory}/models/</c> — not inside the OpenCvSharp NuGet, so the
/// bundle must carry them. See <see href="../../../docs/adr/0035-source-confidentiality-face-blur.md">ADR-0035</see>.
/// </summary>
internal static class FaceDetectorFactory
{
    /// <summary>Sub-folder of <see cref="AppContext.BaseDirectory"/> holding the detector model assets.</summary>
    internal const string ModelsDirectoryName = "models";

    /// <summary>YuNet ONNX model file name (OpenCV Zoo <c>face_detection_yunet</c>, MIT). Pinned name so the bundle copy-step and the loader agree.</summary>
    internal const string YuNetModelFileName = "face_detection_yunet_2023mar.onnx";

    /// <summary>Haar frontal-face cascade file name (OpenCV data, BSD/Apache). Pinned name so the bundle copy-step and the loader agree.</summary>
    internal const string HaarCascadeFileName = "haarcascade_frontalface_default.xml";

    /// <summary>
    /// Build the detector for <paramref name="cfg"/>'s <see cref="ConfidentialityConfig.Detector"/>,
    /// resolving its model asset under <paramref name="baseDirectory"/><c>/models</c>.
    /// </summary>
    /// <param name="cfg">Confidentiality config (caller already checked <see cref="ConfidentialityConfig.Enabled"/>).</param>
    /// <param name="baseDirectory">Executable base directory (normally <see cref="AppContext.BaseDirectory"/>; a parameter so tests can point at a fixture).</param>
    /// <returns>A constructed detector. The caller owns it and must dispose it.</returns>
    /// <exception cref="InvalidOperationException">The model asset is missing, or the backend value is not a known <see cref="FaceDetector"/> (mapped to <see cref="ErrorCodes.PipelineBuildFailed"/> by the producer open path — Phase 4 W4.3 C2).</exception>
    public static IFaceDetector Create(ConfidentialityConfig cfg, string baseDirectory)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        ArgumentException.ThrowIfNullOrEmpty(baseDirectory);

        var modelsDir = Path.Combine(baseDirectory, ModelsDirectoryName);
        return cfg.Detector switch
        {
            FaceDetector.YuNet => new YuNetFaceDetector(ResolveAsset(modelsDir, YuNetModelFileName), cfg.ConfidenceThreshold),
            FaceDetector.Haar => new HaarFaceDetector(ResolveAsset(modelsDir, HaarCascadeFileName)),
            // Closed enum today; the arm keeps the switch exhaustive and fails loud if a future
            // member lands without a detector + bundled asset (CLAUDE.md §Fail fast).
            _ => throw new InvalidOperationException(
                $"Unknown face detector backend '{cfg.Detector}'. ({ErrorCodes.PipelineBuildFailed})"),
        };
    }

    /// <summary>Resolve <paramref name="fileName"/> under <paramref name="modelsDir"/>, failing fast with a clear
    /// error if absent (vs. an opaque native-loader error later).</summary>
    private static string ResolveAsset(string modelsDir, string fileName)
    {
        var path = Path.Combine(modelsDir, fileName);
        if (!File.Exists(path))
        {
            throw new InvalidOperationException(
                $"Face-blur model asset missing: '{path}' not found. Ensure the bundle's '{ModelsDirectoryName}/' folder ships '{fileName}' (build/publish-source.ps1, Phase 4 W4.4). ({ErrorCodes.PipelineBuildFailed})");
        }
        return path;
    }
}
