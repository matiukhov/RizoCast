using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace RizoCast.Contracts.Source;

/// <summary>
/// Helpers for the closed <see cref="AudioLayout"/> enum: parsing into
/// (tracks × channels-per-track), and the cyclic channel-fill algorithm mandated by
/// <see href="../adr/0009-audio-layout-enum-with-cyclic-fill.md">ADR-0009</see>.
/// Source-side contract use retired by
/// <see href="../adr/0057-split-source-pools-per-device-processing.md">ADR-0057 (i)</see>;
/// retained in this assembly for integration-test ConfigBuilder compatibility and the
/// <c>ChannelMaskFor</c>/<c>CodecFamilyFor</c> channel-mask helpers used by pipeline construction.
/// </summary>
public static class AudioLayoutExtensions
{
    private static readonly IReadOnlyDictionary<AudioLayout, (int Tracks, int ChannelsPerTrack)> Map =
        new Dictionary<AudioLayout, (int, int)>
        {
            [AudioLayout.OneByOne] = (1, 1),
            [AudioLayout.OneByTwo] = (1, 2),
            [AudioLayout.OneByThree] = (1, 3),
            [AudioLayout.OneByFour] = (1, 4),
            [AudioLayout.OneByFive] = (1, 5),
            [AudioLayout.OneBySix] = (1, 6),
            [AudioLayout.OneByEight] = (1, 8),
            [AudioLayout.TwoByFour] = (2, 4),
            [AudioLayout.TwoByFive] = (2, 5),
            [AudioLayout.TwoBySix] = (2, 6),
            [AudioLayout.TwoByEight] = (2, 8),
            [AudioLayout.ThreeByFour] = (3, 4),
            [AudioLayout.ThreeByFive] = (3, 5),
            [AudioLayout.FourByFour] = (4, 4),
            [AudioLayout.FourByFive] = (4, 5),
            [AudioLayout.FourByEight] = (4, 8),
            [AudioLayout.EightByEight] = (8, 8),
        };

    /// <summary>
    /// Decomposes the layout into <c>(tracks, channelsPerTrack)</c>. Total channel count is
    /// <c>tracks * channelsPerTrack</c>.
    /// </summary>
    public static (int Tracks, int ChannelsPerTrack) Decompose(this AudioLayout layout)
    {
        if (!Map.TryGetValue(layout, out var pair))
        {
            // Defensive: unreachable while the enum is closed; guards against a new value added without updating Map.
            throw new ArgumentOutOfRangeException(nameof(layout), layout, "Unknown AudioLayout value.");
        }

        return pair;
    }

    /// <summary>
    /// Total channel count produced by the layout — equivalent to <c>tracks * channelsPerTrack</c>.
    /// </summary>
    public static int TotalChannels(this AudioLayout layout)
    {
        var (tracks, channelsPerTrack) = layout.Decompose();
        return tracks * channelsPerTrack;
    }

    /// <summary>
    /// Index mapping for cyclic fill from a <paramref name="sourceChannelCount"/>-channel input to
    /// the layout's total channels: <c>result[i] = i mod sourceChannelCount</c> (ADR-0009 — no
    /// silent downmix, no zero-padding).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when <paramref name="sourceChannelCount"/> is not positive.
    /// </exception>
    public static int[] CyclicFill(int sourceChannelCount, AudioLayout layout)
    {
        if (sourceChannelCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sourceChannelCount), sourceChannelCount,
                "Source channel count must be positive.");
        }

        var total = layout.TotalChannels();
        var result = new int[total];
        for (var i = 0; i < total; i++)
        {
            result[i] = i % sourceChannelCount;
        }

        return result;
    }

    /// <summary>
    /// Build a coefficient matrix for GStreamer's <c>audiomixmatrix</c> element realising
    /// ADR-0009 cyclic-fill for a SINGLE track. Shape <c>[channelsPerTrack][sourceChannelCount]</c>;
    /// each row has one <c>1.0</c> at column <c>(outChannel mod sourceChannelCount)</c>, rest
    /// <c>0.0</c> — direct copy, no summing/weighting.
    /// <para>
    /// Mono-output special case (<c>channelsPerTrack == 1</c>, multi-channel source): take LEFT
    /// only (<c>[1.0, 0.0, ...]</c>), NOT a <c>(0.5, 0.5)</c> average — the Windows capture stack
    /// can produce L/R streams that destructively cancel under naive downmix.
    /// </para>
    /// </summary>
    /// <param name="sourceChannelCount">Number of channels emitted by the capture source — matches <c>capture.audio.format.channelCount</c>.</param>
    /// <param name="channelsPerTrack">Output channel count for one track (<see cref="Decompose"/>'s second tuple element).</param>
    /// <returns>Two-dimensional jagged array <c>matrix[outChannel][inChannel]</c> in row-major order.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when either argument is non-positive.</exception>
    public static double[][] BuildCyclicCoefficientMatrix(int sourceChannelCount, int channelsPerTrack)
    {
        if (sourceChannelCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sourceChannelCount), sourceChannelCount, "Source channel count must be positive.");
        }
        if (channelsPerTrack <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(channelsPerTrack), channelsPerTrack, "Channels per track must be positive.");
        }

        var matrix = new double[channelsPerTrack][];

        // Mono output: take left-only to avoid Windows capture L+R cancellation. Cyclic-fill
        // would emit the same row [1, 0, ...] for c=0 anyway — branch is documentation-as-code.
        if (channelsPerTrack == 1)
        {
            var row = new double[sourceChannelCount];
            row[0] = 1.0;
            matrix[0] = row;
            return matrix;
        }

        for (var c = 0; c < channelsPerTrack; c++)
        {
            var row = new double[sourceChannelCount];
            row[c % sourceChannelCount] = 1.0;
            matrix[c] = row;
        }
        return matrix;
    }

    /// <summary>
    /// Serialise a coefficient matrix into the textual form accepted by
    /// <c>audiomixmatrix.matrix</c> via <c>gst_util_set_object_arg</c>: a GValue array of arrays
    /// of doubles, <c>&lt;&lt;(double)c00,(double)c01,...&gt;,&lt;(double)c10,...&gt;&gt;</c>.
    /// <para>
    /// The <c>(double)</c> typecast prefix is mandatory: without it GStreamer infers <c>int</c>
    /// for unsuffixed literals and the property setter rejects them ("value array is not a list
    /// of doubles").
    /// </para>
    /// </summary>
    public static string FormatMatrixForAudioMixMatrix(double[][] matrix)
    {
        ArgumentNullException.ThrowIfNull(matrix);

        var sb = new StringBuilder();
        sb.Append("<");
        for (var r = 0; r < matrix.Length; r++)
        {
            if (r > 0) sb.Append(',');
            sb.Append('<');
            var row = matrix[r];
            for (var c = 0; c < row.Length; c++)
            {
                if (c > 0) sb.Append(',');
                // InvariantCulture: "1.0"/"0.5" — a comma decimal would break the comma-separated list.
                sb.Append("(double)").Append(row[c].ToString("0.0##############", CultureInfo.InvariantCulture));
            }
            sb.Append('>');
        }
        sb.Append('>');
        return sb.ToString();
    }

    /// <summary>
    /// GStreamer channel-mask bitmask for an N-channel layout, codec-aware.
    /// <para>
    /// Bit positions follow <c>GstAudioChannelPosition</c>: bit 0 = FRONT_LEFT, 1 = FRONT_RIGHT,
    /// 2 = FRONT_CENTER, 3 = LFE1, 4 = REAR_LEFT, 5 = REAR_RIGHT, 8 = REAR_CENTER,
    /// 10 = SIDE_LEFT, 11 = SIDE_RIGHT.
    /// </para>
    /// <para>
    /// Why codec-aware: 4-channel AAC and Opus disagree on the fourth speaker — Opus family-1 is
    /// quad FL+FR+RL+RR (mask 0x33), AAC <c>channel_configuration=4</c> is 4.0 with a rear-center
    /// (FL+FR+FC+RC = 0x107). A wrong mask conflicts with the codec's internal layout: at best
    /// <c>avenc_aac</c> rejects at negotiation, at worst <c>matroskamux</c> silently drops the
    /// audio caps → MKV with no audio track. The codec-canonical AAC 4.0 mask (0x107) returned
    /// for <see cref="AudioCodecFamily.Aac"/> plays in VLC and Chrome MSE LL-DASH on both AAC
    /// encoders (<c>fdkaacenc</c>, <c>avenc_aac</c>).
    /// </para>
    /// <para>
    /// Mono (channelCount == 1) returns <c>0</c> = "unpositioned" per GStreamer's MONO/NONE rule
    /// (only single-channel audio may legally have zero mask bits).
    /// </para>
    /// </summary>
    /// <param name="channelCount">Channel count for one logical track — must be a value from the closed <see cref="AudioLayout"/> set (1, 2, 3, 4, 5, 6, 8).</param>
    /// <param name="codec">Encoder family that will consume the masked caps. <see cref="AudioCodecFamily.Aac"/> picks AAC-canonical layouts (FL+FR+FC+RC for 4ch); <see cref="AudioCodecFamily.Opus"/> picks Opus family-1 layouts (quad FL+FR+RL+RR for 4ch).</param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Channel count outside the closed AudioLayout set. Defensive — closed enum values can't
    /// produce out-of-range counts, but the helper accepts <c>int</c> for call-site convenience.
    /// </exception>
    public static ulong ChannelMaskFor(int channelCount, AudioCodecFamily codec)
    {
        return channelCount switch
        {
            1 => 0x00UL,                                            // MONO / unpositioned.
            2 => 0x03UL,                                            // FL+FR (both codecs).
            3 => 0x07UL,                                            // FL+FR+FC — AAC channel_configuration=3.
            4 => codec == AudioCodecFamily.Aac ? 0x107UL : 0x33UL,  // AAC 4.0 (FL+FR+FC+RC) vs Opus quad (FL+FR+RL+RR). See class XML-doc.
            5 => 0x37UL,                                            // FL+FR+FC+RL+RR — 5.0 (no LFE).
            6 => 0x3FUL,                                            // 5.1: FL+FR+FC+LFE+RL+RR.
            8 => 0xC3FUL,                                           // 7.1: 5.1 + SL+SR (AAC channel_configuration=7).
            _ => throw new ArgumentOutOfRangeException(nameof(channelCount), channelCount,
                "Channel count is outside the AudioLayout closed-enum set (1, 2, 3, 4, 5, 6, 8)."),
        };
    }

    /// <summary>
    /// Translate a device's audio codec (<see cref="DeviceAudioCodec"/>, ADR-0057 (f) — the
    /// coupled <c>EncoderPreset</c> is deleted) into the codec family that drives codec-aware
    /// mask selection in <see cref="ChannelMaskFor"/>.
    /// </summary>
    public static AudioCodecFamily CodecFamilyFor(DeviceAudioCodec codec) => codec switch
    {
        DeviceAudioCodec.Opus => AudioCodecFamily.Opus,
        DeviceAudioCodec.Aac => AudioCodecFamily.Aac,
        _ => throw new ArgumentOutOfRangeException(nameof(codec), codec, "Unknown DeviceAudioCodec value."),
    };
}

/// <summary>
/// Audio codec family for channel-mask selection — see
/// <see cref="AudioLayoutExtensions.ChannelMaskFor"/>. Only 4-channel currently disambiguates
/// (AAC 4.0 vs Opus quad); an enum rather than a bool so future codecs can join without
/// breaking call sites.
/// </summary>
public enum AudioCodecFamily
{
    /// <summary>MPEG-4 AAC (any profile). Uses ISO/IEC 14496-3 <c>channel_configuration</c> layouts.</summary>
    Aac,

    /// <summary>Opus. Uses RFC 7845 family-1 channel mappings.</summary>
    Opus,
}
