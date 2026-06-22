using System.Text.Json.Serialization;

namespace RizoCast.Contracts.Source;

/// <summary>
/// Closed discriminator for audio pool sources (<c>audioSources[].kind</c>). Disjoint from
/// <see cref="VideoSourceKind"/> by design — split side-specific pools
/// (<see href="../../../docs/adr/0057-split-source-pools-per-device-processing.md">ADR-0057 (a)</see>).
/// <see cref="TestAudio"/> replaces the deleted node-global test mode (ADR-0057 (b)).
/// Explicit <c>[JsonConverter]</c> keeps the wire token stable independent of the context-level
/// converter (no silent kind substitution).
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<AudioSourceKind>))]
public enum AudioSourceKind
{
    /// <summary>Audio capture device addressed by a structured ID (<c>wasapi2:</c>/<c>asio:</c>/<c>dlb:</c>)
    /// in <see cref="AudioPoolSource.DeviceId"/> + an editable capture profile in
    /// <see cref="AudioPoolSource.AudioFormat"/>, on the native-capture/working-rate path (ADR-0053).</summary>
    [JsonStringEnumMemberName("mic")]
    Mic = 0,

    /// <summary>Synthetic <c>audiotestsrc</c>-style source carrying its channel count in
    /// <see cref="AudioPoolSource.TestAudio"/>, synthesized at the 48 kHz working rate. Always runnable
    /// (no hardware). Emits a CLEAN pattern (per-channel routing tones) — diagnostics are device-level
    /// instrumentation (ADR-0057 (b)/(c)).</summary>
    [JsonStringEnumMemberName("test-audio")]
    TestAudio = 1,
}

/// <summary>
/// Synthetic audio source profile. Honoured only when the owning source's
/// <see cref="AudioPoolSource.Kind"/> is <see cref="AudioSourceKind.TestAudio"/>. Each test source
/// carries its OWN channel count, so synthetic feeds may coexist and mix with real mics in one
/// virtual device (<see href="../../../docs/adr/0057-split-source-pools-per-device-processing.md">ADR-0057 (b)</see>).
/// </summary>
public sealed record TestAudioConfig
{
    /// <summary>Channel count of the synthesized stream (per-channel routing tones at the 48 kHz
    /// working rate). Must be ≥ 1 for the source to be runnable.</summary>
    public required int ChannelCount { get; init; }
}

/// <summary>
/// One entry in the audio pool (<c>audioSources[]</c> on <see cref="SourceConfig"/>),
/// discriminated by <see cref="Kind"/>
/// (<see href="../../../docs/adr/0057-split-source-pools-per-device-processing.md">ADR-0057 (a)</see>).
/// Only the field(s) meaningful for the given <see cref="Kind"/> are honoured.
///
/// <para>
/// <b>Identity rules (ADR-0057 (g)):</b> <see cref="Id"/> is internal, auto-generated on add;
/// <see cref="Name"/> is resolved from the hardware map at add time — the operator never types
/// either. Duplicate hardware is UI-enforced; per
/// <see href="../../../docs/adr/0010-no-config-validation-trust-operator.md">ADR-0010</see> the
/// server does NOT validate uniqueness.
/// </para>
/// </summary>
public sealed record AudioPoolSource
{
    /// <summary>Internal stable pool-local identifier referenced by
    /// <see cref="VirtualDevice.AudioSourceIds"/>. Auto-generated short slug (UI convention
    /// <c>as-</c> + 4 hex; contract does not rely on the prefix), never operator-typed (ADR-0057 (g)).
    /// Unique within the audio pool; an unresolved reference surfaces as
    /// <see cref="Errors.ErrorCodes.ViewSourceUnresolved"/> at device runnability.</summary>
    public required string Id { get; init; }

    /// <summary>Display name resolved from the hardware map at add time — device enumeration
    /// name for <see cref="AudioSourceKind.Mic"/>, auto <c>"Test audio N"</c> for
    /// <see cref="AudioSourceKind.TestAudio"/>. Never typed by the operator (ADR-0057 (g)).</summary>
    public required string Name { get; init; }

    /// <summary>Source discriminator. Selects which addressing/format fields below are meaningful (ADR-0057 (a)).</summary>
    public required AudioSourceKind Kind { get; init; }

    /// <summary>Structured device ID for <see cref="AudioSourceKind.Mic"/>
    /// (<c>wasapi2:</c>/<c>asio:</c>/<c>dlb:</c>). Null/empty = not yet configured (runnability
    /// rejects). Ignored for <see cref="AudioSourceKind.TestAudio"/>.</summary>
    public string? DeviceId { get; init; }

    /// <summary>Editable capture profile for <see cref="AudioSourceKind.Mic"/>
    /// (sampleRate/channelCount/format from the device's capability list — seeding picks the device
    /// default, the operator may change it; ADR-0057 (a)). Null = not yet configured. Ignored for
    /// <see cref="AudioSourceKind.TestAudio"/>. Reuses <see cref="AudioFormat"/> verbatim.</summary>
    public AudioFormat? AudioFormat { get; init; }

    /// <summary>Synthetic-source profile — honoured only when <see cref="Kind"/> is
    /// <see cref="AudioSourceKind.TestAudio"/>. Null on a test-audio source = not runnable (ADR-0057 (b)).</summary>
    public TestAudioConfig? TestAudio { get; init; }
}
