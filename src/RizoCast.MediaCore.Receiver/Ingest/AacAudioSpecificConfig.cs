using System;
using System.Globalization;

namespace RizoCast.MediaCore.Receiver.Ingest;

/// <summary>
/// Parses the AAC AudioSpecificConfig (ASC) hex string from the SDP
/// <c>a=fmtp:&lt;pt&gt; ...; config=&lt;HEX&gt;</c> of an MPEG4-GENERIC RTP payload (RFC 3640 §4.1).
/// The ASC is the authoritative channel-layout declaration — the <c>a=rtpmap</c> line for
/// <c>MPEG4-GENERIC</c> carries no channel count, and the prior "assume stereo" fallback
/// silently mis-advertised every multichannel source.
///
/// <para>
/// <b>Bit layout (ISO/IEC 14496-3 §1.6.2.1, big-endian MSB-first).</b>
/// <list type="bullet">
///   <item><description><c>5 bits</c> audioObjectType; if 31, escape-extended by <c>6 more bits</c>.</description></item>
///   <item><description><c>4 bits</c> samplingFrequencyIndex; if 15 (0xF), a <c>24-bit</c> explicit rate follows.</description></item>
///   <item><description><c>4 bits</c> channelConfiguration. <c>1..7</c> map to canonical layouts
///     (<see cref="ChannelCountFromConfiguration"/>); <c>0</c> = Program Config Element, surfaced as
///     <see langword="null"/> (PCE parse out of scope — aacparse later emits the resolved count via caps).</description></item>
/// </list>
/// </para>
///
/// <para>
/// <b>Why not delegate to aacparse.</b> It emits the channel count only after PLAY, but the DASH MPD
/// is built at no-more-pads time (right after DESCRIBE+SETUP). Parsing the SDP <c>config=</c> hex
/// synchronously closes the gap; parser-caps remains a fallback for <c>config=00</c> (PCE) or absent config.
/// </para>
/// </summary>
internal static class AacAudioSpecificConfig
{
    /// <summary>Try to extract the channel count from an AudioSpecificConfig hex string.</summary>
    /// <param name="configHex">Hex from SDP fmtp <c>config=</c>. Case-insensitive; whitespace and leading <c>0x</c> tolerated; must be an even number of hex digits.</param>
    /// <param name="channelCount">Resolved channel count when the function returns true.</param>
    /// <returns>
    /// True when ≥2 ASC bytes parsed and <c>channelConfiguration</c> resolved to <c>{1..7}</c>.
    /// False when the hex is malformed/too short, configuration is 0 (PCE), or reserved (8..15).
    /// </returns>
    public static bool TryReadChannelCount(string? configHex, out int channelCount)
    {
        channelCount = 0;
        if (string.IsNullOrWhiteSpace(configHex)) return false;

        // Normalise leading "0x" / whitespace and verify even length.
        var clean = configHex.Trim();
        if (clean.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) clean = clean[2..];
        if (clean.Length == 0 || (clean.Length % 2) != 0) return false;

        // Minimum ASC is 2 bytes (AOT 5b + SFI 4b + chCfg 4b + 3b pad); escape paths below push
        // chCfg deeper, so TryReadBits re-checks bounds before each read.
        var bytes = new byte[clean.Length / 2];
        for (var i = 0; i < bytes.Length; i++)
        {
            if (!byte.TryParse(clean.AsSpan(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out bytes[i]))
            {
                return false;
            }
        }

        var reader = new BitReader(bytes);

        // AOT: 5 bits, escape-extended by 6 more when 31.
        if (!reader.TryReadBits(5, out var aot)) return false;
        if (aot == 31)
        {
            if (!reader.TryReadBits(6, out _)) return false;
        }

        // samplingFrequencyIndex: 4 bits; 0xF inserts a 24-bit explicit rate.
        if (!reader.TryReadBits(4, out var sfi)) return false;
        if (sfi == 15)
        {
            if (!reader.TryReadBits(24, out _)) return false;
        }

        // channelConfiguration: 4 bits.
        if (!reader.TryReadBits(4, out var chCfg)) return false;

        return ChannelCountFromConfiguration(chCfg, out channelCount);
    }

    /// <summary>
    /// Map AAC ASC <c>channelConfiguration</c> (ISO/IEC 14496-3 §1.6.3.4, table 1.19)
    /// to a concrete channel count. Returns false for the PCE escape (0) and reserved
    /// range (8..15); callers fall back to <c>notify::caps</c> on the parser src pad.
    /// </summary>
    internal static bool ChannelCountFromConfiguration(int channelConfiguration, out int channelCount)
    {
        // Canonical map: 1→1, 2→2, 3→3, 4→4, 5→5, 6→6 (5.1), 7→8 (7.1).
        switch (channelConfiguration)
        {
            case 1: channelCount = 1; return true;
            case 2: channelCount = 2; return true;
            case 3: channelCount = 3; return true;
            case 4: channelCount = 4; return true;
            case 5: channelCount = 5; return true;
            case 6: channelCount = 6; return true;
            case 7: channelCount = 8; return true;
            default:
                // 0 = PCE (custom layout), 8..15 = reserved — both "unknown", caller defers to parser caps.
                channelCount = 0;
                return false;
        }
    }

    /// <summary>
    /// Minimal big-endian MSB-first bit reader — ASC is bit-packed across byte boundaries,
    /// so <c>BinaryReader</c> won't do.
    /// </summary>
    private struct BitReader
    {
        private readonly byte[] _buf;
        private int _bitOffset;

        public BitReader(byte[] buf)
        {
            _buf = buf;
            _bitOffset = 0;
        }

        /// <summary>
        /// Read <paramref name="bitCount"/> bits as an unsigned int (MSB-first); false if too few bits left.
        /// </summary>
        public bool TryReadBits(int bitCount, out int value)
        {
            value = 0;
            // ≤24 covers ASC's widest field (explicit-rate) and keeps the shifts safe in int range.
            if (bitCount <= 0 || bitCount > 24) return false;
            if (_bitOffset + bitCount > _buf.Length * 8) return false;

            for (var i = 0; i < bitCount; i++)
            {
                var byteIdx = _bitOffset >> 3;
                var bitInByte = 7 - (_bitOffset & 7); // MSB-first.
                var bit = (_buf[byteIdx] >> bitInByte) & 1;
                value = (value << 1) | bit;
                _bitOffset++;
            }
            return true;
        }
    }
}
