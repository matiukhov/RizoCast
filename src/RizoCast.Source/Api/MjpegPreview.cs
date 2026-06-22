using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using RizoCast.MediaCore.Source.Preview;

namespace RizoCast.Source.Api;

/// <summary>
/// Shared <c>multipart/x-mixed-replace</c> (MJPEG) response engine for every preview endpoint
/// (ADR-0021 mechanics): device-scoped (<see cref="DeviceEndpoints"/>), per-source raw, and
/// catalog-device (ADR-0069). Given a started preview host's <see cref="PreviewFrameStore"/>, it writes
/// the response headers and streams latched JPEG frames until the client disconnects or the pipeline
/// faults (<see cref="PreviewFrameStore.Clear"/> → null wake). Host create/dispose stays with each
/// caller — this only owns the wire format, so the three preview hosts (different types) share one writer.
/// </summary>
internal static class MjpegPreview
{
    private const string Boundary = "rzc-preview-frame";
    private static readonly byte[] BoundaryBytes = Encoding.ASCII.GetBytes($"--{Boundary}\r\n");
    private static readonly byte[] PartTrailingCrLf = { (byte)'\r', (byte)'\n' };

    /// <summary>
    /// Set the multipart headers and stream frames from <paramref name="frames"/> until cancelled or the
    /// store is cleared (fault/teardown). Returns on a clean end; the caller's catch/finally disposes the
    /// host. Throws on a client write error (IOException) / cancellation — callers handle both as a normal
    /// disconnect.
    /// </summary>
    public static async Task PumpAsync(HttpContext ctx, PreviewFrameStore frames, CancellationToken ct)
    {
        ctx.Response.StatusCode = StatusCodes.Status200OK;
        ctx.Response.ContentType = $"multipart/x-mixed-replace; boundary={Boundary}";
        ctx.Response.Headers.CacheControl = "no-store";
        ctx.Response.Headers.Pragma = "no-cache";
        // Defeats nginx-style buffering intermediaries; harmless if none present.
        ctx.Response.Headers["X-Accel-Buffering"] = "no";

        await ctx.Response.StartAsync(ct).ConfigureAwait(false);

        // Push any latched frame immediately so the first image doesn't wait a producer/compositor tick.
        var (initialBytes, _) = frames.TryGet();
        if (initialBytes is not null && initialBytes.Length > 0)
        {
            await WriteFrameAsync(ctx.Response.Body, initialBytes, ct).ConfigureAwait(false);
        }

        // Steady-state: await next pulse, write frame. Null = Clear() fired (pipeline fault / teardown);
        // return cleanly so the caller's finally disposes the host.
        while (!ct.IsCancellationRequested)
        {
            var frame = await frames.WaitForUpdateAsync(ct).ConfigureAwait(false);
            if (frame is null)
            {
                break;
            }
            await WriteFrameAsync(ctx.Response.Body, frame, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Emit one multipart part: boundary, headers, payload, trailing CRLF, flush. Sequenced awaits let a
    /// slow client back-pressure Kestrel instead of piling bytes in the buffer (ADR-0021).
    /// </summary>
    private static async Task WriteFrameAsync(Stream body, byte[] frame, CancellationToken ct)
    {
        await body.WriteAsync(BoundaryBytes, ct).ConfigureAwait(false);

        var headers = Encoding.ASCII.GetBytes(
            "Content-Type: image/jpeg\r\nContent-Length: "
            + frame.Length.ToString(CultureInfo.InvariantCulture)
            + "\r\n\r\n");
        await body.WriteAsync(headers, ct).ConfigureAwait(false);

        await body.WriteAsync(frame, ct).ConfigureAwait(false);
        await body.WriteAsync(PartTrailingCrLf, ct).ConfigureAwait(false);

        await body.FlushAsync(ct).ConfigureAwait(false);
    }
}
