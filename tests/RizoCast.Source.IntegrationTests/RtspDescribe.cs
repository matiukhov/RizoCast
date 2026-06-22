using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace RizoCast.Source.IntegrationTests;

/// <summary>
/// Minimal RTSP <c>DESCRIBE</c> client used by smoke tests to confirm the RTSP server is
/// accepting connections and returning a well-formed SDP without taking a dependency on
/// gstreamer-sharp in the test process. Speaks just enough of RFC 2326 §10.2 to extract
/// the SDP and count its <c>m=</c> lines per media type.
///
/// <para>
/// Wave 4+ replaces this with a full gstreamer-sharp <c>rtspsrc</c> probe that decodes
/// audio/video for FFT analysis. This text-protocol probe stays as the cheapest possible
/// gate: "did the RTSP server answer, and does the SDP describe the tracks the layout
/// promised?"
/// </para>
/// </summary>
internal static class RtspDescribe
{
    public sealed record DescribeResult(int StatusCode, string StatusLine, int VideoTrackCount, int AudioTrackCount, string Sdp);

    /// <summary>
    /// Send a single DESCRIBE request and parse the response. Caller is responsible for
    /// supplying a deadline via <paramref name="ct"/> if needed — the network operations
    /// honour cancellation.
    /// </summary>
    public static async Task<DescribeResult> DescribeAsync(string host, int port, string mountPoint, CancellationToken ct = default)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(host, port, ct).ConfigureAwait(false);
        using var stream = client.GetStream();

        // Build the request body. RTSP uses CRLF line endings exactly like HTTP/1.x.
        // The Accept header is the conventional hint; gst-rtsp-server happily returns
        // SDP without it, but pleasant to send for parity with real clients.
        var request =
            $"DESCRIBE rtsp://{host}:{port}{mountPoint} RTSP/1.0\r\n"
            + "CSeq: 1\r\n"
            + "Accept: application/sdp\r\n"
            + "User-Agent: RizoCast-Integration-Test/1.0\r\n"
            + "\r\n";
        var requestBytes = Encoding.ASCII.GetBytes(request);
        await stream.WriteAsync(requestBytes, ct).ConfigureAwait(false);

        // Read the response in two stages: headers (delimited by blank CRLF line), then
        // body (length from Content-Length). A 4-KB buffer comfortably covers any SDP
        // gst-rtsp-server emits for the layouts in scope (≤ 4 audio tracks + 1 video).
        using var ms = new MemoryStream();
        var buffer = new byte[4096];
        var headerEnd = -1;
        while (headerEnd < 0)
        {
            var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read <= 0)
            {
                throw new IOException("RTSP DESCRIBE: socket closed before headers ended.");
            }
            ms.Write(buffer, 0, read);
            headerEnd = FindHeaderEnd(ms.GetBuffer(), (int)ms.Length);
        }

        var fullBytes = ms.GetBuffer();
        var totalRead = (int)ms.Length;
        var headerText = Encoding.ASCII.GetString(fullBytes, 0, headerEnd);
        var (statusCode, statusLine) = ParseStatus(headerText);
        var contentLength = ParseContentLength(headerText);

        var bodyStart = headerEnd + 4; // skip CRLFCRLF
        var bodyBytesRead = totalRead - bodyStart;
        while (bodyBytesRead < contentLength)
        {
            var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read <= 0) break;
            ms.Write(buffer, 0, read);
            bodyBytesRead += read;
        }

        var sdp = Encoding.ASCII.GetString(ms.GetBuffer(), bodyStart, Math.Min(bodyBytesRead, contentLength));
        var (video, audio) = CountMediaLines(sdp);
        return new DescribeResult(statusCode, statusLine, video, audio, sdp);
    }

    /// <summary>Locate <c>\r\n\r\n</c> in the buffer; returns index of the first CR, or -1.</summary>
    private static int FindHeaderEnd(byte[] buffer, int length)
    {
        for (var i = 0; i < length - 3; i++)
        {
            if (buffer[i] == '\r' && buffer[i + 1] == '\n' && buffer[i + 2] == '\r' && buffer[i + 3] == '\n')
            {
                return i;
            }
        }
        return -1;
    }

    private static (int Code, string Line) ParseStatus(string headerText)
    {
        var firstLineEnd = headerText.IndexOf('\r');
        if (firstLineEnd < 0) throw new IOException("RTSP DESCRIBE: no status line.");
        var line = headerText[..firstLineEnd];
        // Format: "RTSP/1.0 200 OK" — split on spaces, take field 1 as code.
        var parts = line.Split(' ', 3);
        if (parts.Length < 2 || !int.TryParse(parts[1], out var code))
        {
            throw new IOException($"RTSP DESCRIBE: malformed status line '{line}'.");
        }
        return (code, line);
    }

    private static int ParseContentLength(string headerText)
    {
        // Case-insensitive header lookup. gst-rtsp-server is consistent about
        // "Content-Length" capitalisation, but RFC 2326 §5 permits case folding so we
        // tolerate the variation.
        foreach (var line in headerText.Split("\r\n"))
        {
            var colon = line.IndexOf(':');
            if (colon < 0) continue;
            var name = line[..colon].Trim();
            if (string.Equals(name, "Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                var value = line[(colon + 1)..].Trim();
                if (int.TryParse(value, out var n)) return n;
            }
        }
        return 0;
    }

    private static (int Video, int Audio) CountMediaLines(string sdp)
    {
        var video = 0;
        var audio = 0;
        foreach (var raw in sdp.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            // SDP m= lines: "m=<media> <port> <proto> <fmt>". We only care about the
            // media type token. Phase 1b's gst-rtsp-server emits exactly one m= per
            // payloader, so counts here equal per-track counts on the wire.
            if (line.StartsWith("m=video ", StringComparison.Ordinal)) video++;
            else if (line.StartsWith("m=audio ", StringComparison.Ordinal)) audio++;
        }
        return (video, audio);
    }
}
