using System.Collections.Generic;
using System.Linq;
using RizoCast.Contracts.Source;
using RizoCast.Source.Config;

namespace RizoCast.Source.Capture;

/// <summary>
/// Resolves pool-source ids to their definitions and lists the node-local pools. Thin
/// read-through over <see cref="ISourceConfigStore.Current"/> — the pools are node-local config
/// collections (ADR-0042, split into video/audio per ADR-0057 (a)), not a distributed registry,
/// so this holds no state of its own and always reflects the latest written config.
/// </summary>
public interface ISourcePoolRegistry
{
    /// <summary>The video pool source with <paramref name="sourceId"/>, or <c>null</c> when no entry
    /// has that id. Callers that require resolution must fail loud with
    /// <see cref="RizoCast.Contracts.Errors.ErrorCodes.ViewSourceUnresolved"/> (ADR-0042/0044).</summary>
    VideoPoolSource? ResolveVideo(string sourceId);

    /// <summary>Audio-pool counterpart of <see cref="ResolveVideo"/>.</summary>
    AudioPoolSource? ResolveAudio(string sourceId);

    /// <summary>The configured video pool, in declaration order.</summary>
    IReadOnlyList<VideoPoolSource> ListVideo();

    /// <summary>The configured audio pool, in declaration order.</summary>
    IReadOnlyList<AudioPoolSource> ListAudio();
}

/// <summary>
/// Default <see cref="ISourcePoolRegistry"/> — resolves against the in-memory config snapshot.
/// Registered as a singleton; safe to capture because <see cref="ISourceConfigStore.Current"/>
/// always returns the current document (the store swaps the snapshot atomically on write).
/// </summary>
internal sealed class SourcePoolRegistry : ISourcePoolRegistry
{
    private readonly ISourceConfigStore _configStore;

    /// <summary>Creates the registry over the host's single config store.</summary>
    public SourcePoolRegistry(ISourceConfigStore configStore) => _configStore = configStore;

    /// <inheritdoc />
    // FirstOrDefault (not Single): ids are NOT validated for uniqueness at save (ADR-0010);
    // a duplicate id resolves to the first declared, deterministically.
    public VideoPoolSource? ResolveVideo(string sourceId) =>
        _configStore.Current.VideoSources.FirstOrDefault(s => s.Id == sourceId);

    /// <inheritdoc />
    public AudioPoolSource? ResolveAudio(string sourceId) =>
        _configStore.Current.AudioSources.FirstOrDefault(s => s.Id == sourceId);

    /// <inheritdoc />
    public IReadOnlyList<VideoPoolSource> ListVideo() => _configStore.Current.VideoSources;

    /// <inheritdoc />
    public IReadOnlyList<AudioPoolSource> ListAudio() => _configStore.Current.AudioSources;
}
