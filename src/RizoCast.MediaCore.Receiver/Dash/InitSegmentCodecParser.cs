using System;
using System.Globalization;
using System.Text;

namespace RizoCast.MediaCore.Receiver.Dash;

/// <summary>
/// Parses the codec-config box embedded in a CMAF init segment (<c>ftyp+moov</c> from
/// cmafmux's first sample) to derive the precise RFC 6381 <c>@codecs</c> string for the
/// MPD's <c>&lt;Representation&gt;</c>.
///
/// <para>
/// WHY: a hard-coded fallback (e.g. <c>avc1.42E01E</c>) mismatches what encoders actually
/// produce (<c>qsvh264enc</c> defaults to High@L4.0 <c>avc1.640028</c>), and the MPD-vs-
/// <c>avcC</c> profile mismatch makes Chrome MSE reject the SourceBuffer (dash.js stalls).
/// Reading the real config guarantees the MPD advertises the true bitstream. AV1 via <c>av1C</c>.
/// </para>
///
/// <para>
/// Approach: init segment is small (&lt;1 KB); the config boxes nest under
/// <c>stsd.&lt;sample-entry&gt;</c>, but the 4-byte tag <c>avcC</c>/<c>av1C</c> appears exactly
/// once and can't collide with payload, so a forward byte-scan finds it reliably.
/// </para>
///
/// <para>See <see href="../../../docs/adr/0025-cmafmux-with-managed-mpd-writer.md">ADR-0025</see>
/// for the cmafmux + managed MpdWriter design.</para>
/// </summary>
internal static class InitSegmentCodecParser
{
    /// <summary>
    /// Derive the RFC 6381 video codec string from <paramref name="initSegment"/>.
    /// <see langword="true"/> + populated <paramref name="codecs"/> on success;
    /// <see langword="false"/> (caller keeps the static-fallback string) on unsupported
    /// encoding or malformed segment.
    /// </summary>
    /// <param name="initSegment">Raw CMAF init segment bytes (<c>ftyp+moov</c>).</param>
    /// <param name="encodingName">RTP encoding-name (<c>H264</c> or <c>AV1</c>).</param>
    /// <param name="codecs">Derived codec string on success; unchanged on failure.</param>
    public static bool TryDeriveVideoCodecs(byte[] initSegment, string encodingName, out string codecs)
    {
        codecs = string.Empty;
        if (initSegment is null || initSegment.Length < 16) return false;

        return encodingName switch
        {
            "H264" => TryDeriveAvc1(initSegment, out codecs),
            // Color params (primaries/transfer/matrix/range) are NOT in av1C; we assume
            // BT.709 limited (DASH-IF safe default, matches our Source pipeline).
            "AV1" => TryDeriveAv01(initSegment, out codecs),
            _ => false,
        };
    }

    /// <summary>
    /// Parse the <c>avcC</c> (AVC Decoder Configuration Record per ISO/IEC 14496-15) and
    /// emit <c>avc1.PPCCLL</c> where PP = AVCProfileIndication, CC = profile_compatibility,
    /// LL = AVCLevelIndication — all in upper-case hex per RFC 6381.
    /// </summary>
    private static bool TryDeriveAvc1(byte[] init, out string codecs)
    {
        codecs = string.Empty;
        var idx = FindBoxPayloadOffset(init, "avcC");
        if (idx < 0 || idx + 4 > init.Length) return false;

        // avcC layout: [0]=configurationVersion (ignored), [1]=AVCProfileIndication,
        // [2]=profile_compatibility, [3]=AVCLevelIndication.
        var profileIdc = init[idx + 1];
        var profileCompat = init[idx + 2];
        var levelIdc = init[idx + 3];

        codecs = string.Create(CultureInfo.InvariantCulture, $"avc1.{profileIdc:X2}{profileCompat:X2}{levelIdc:X2}");
        return true;
    }

    /// <summary>
    /// Parse the <c>av1C</c> (AV1 Codec Configuration Record per AV1 Codec ISO Media File
    /// Format Binding) and emit the full RFC 6381 AV1 codec string:
    /// <c>av01.&lt;profile&gt;.&lt;level&gt;&lt;tier&gt;.&lt;bitDepth&gt;.&lt;monochrome&gt;.&lt;chromaSubX&gt;&lt;chromaSubY&gt;&lt;chromaSamplePos&gt;.01.01.01.0</c>.
    /// Color parameters are assumed BT.709 limited — see method group XML-doc.
    /// </summary>
    private static bool TryDeriveAv01(byte[] init, out string codecs)
    {
        codecs = string.Empty;
        var idx = FindBoxPayloadOffset(init, "av1C");
        if (idx < 0 || idx + 4 > init.Length) return false;

        // av1C layout (first 4 bytes carry everything; [0] marker/version + [3] presentation
        // delay are not in the codec string):
        //   [1] seq_profile(3) | seq_level_idx_0(5)
        //   [2] seq_tier_0(1) | high_bitdepth(1) | twelve_bit(1) | monochrome(1)
        //       | chroma_subsampling_x(1) | chroma_subsampling_y(1) | chroma_sample_position(2)
        var b1 = init[idx + 1];
        var b2 = init[idx + 2];

        var seqProfile = (b1 >> 5) & 0x07;            // 0=Main, 1=High, 2=Professional
        var seqLevelIdx = b1 & 0x1F;                  // 0..31, encoded as two-digit decimal in codec string
        var seqTier = (b2 >> 7) & 0x01;               // 0=Main ('M'), 1=High ('H')
        var highBitdepth = (b2 >> 6) & 0x01;
        var twelveBit = (b2 >> 5) & 0x01;
        var monochrome = (b2 >> 4) & 0x01;
        var subX = (b2 >> 3) & 0x01;
        var subY = (b2 >> 2) & 0x01;
        var samplePos = b2 & 0x03;

        // Bit depth: high_bitdepth=0 → 8; (high_bitdepth=1, twelve_bit=0) → 10; both=1 → 12.
        var bitDepth = highBitdepth == 0 ? 8 : (twelveBit == 0 ? 10 : 12);
        var tierChar = seqTier == 0 ? 'M' : 'H';

        // Color params hardcoded BT.709 limited (primaries/transfer/matrix=1, range=0) —
        // matches what Source's encoder presets produce per ADR-0004.
        codecs = string.Create(CultureInfo.InvariantCulture,
            $"av01.{seqProfile}.{seqLevelIdx:D2}{tierChar}.{bitDepth:D2}.{monochrome}.{subX}{subY}{samplePos}.01.01.01.0");
        return true;
    }

    /// <summary>
    /// Forward-scan for the 4-byte ASCII box <paramref name="tag"/>, returning the offset
    /// just after the tag (start of box payload), or -1 if absent. Byte-substring scan
    /// rather than a full ISOBMFF walk is safe: config tags (<c>avcC</c>, <c>av1C</c>) appear
    /// exactly once and can't collide with payload data.
    /// </summary>
    private static int FindBoxPayloadOffset(byte[] buffer, string tag)
    {
        var tagBytes = Encoding.ASCII.GetBytes(tag);
        if (tagBytes.Length != 4) return -1;
        for (var i = 0; i <= buffer.Length - 4; i++)
        {
            if (buffer[i] == tagBytes[0] &&
                buffer[i + 1] == tagBytes[1] &&
                buffer[i + 2] == tagBytes[2] &&
                buffer[i + 3] == tagBytes[3])
            {
                return i + 4;
            }
        }
        return -1;
    }
}
