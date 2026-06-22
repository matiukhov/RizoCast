using System;
using System.IO;

namespace RizoCast.Source.IntegrationTests;

/// <summary>
/// Minimal 24-bit BGR Windows Bitmap (BMP) writer. No PNG library dependency — the
/// integration test harness only needs to save burst-aligned frames for human forensic
/// review, and BMP's trivial header + raw-pixel format is enough. Operators viewing
/// the output use Windows Photos or any standard image viewer (all of which support BMP).
///
/// <para>
/// <b>Trade-offs.</b> BMP is uncompressed → 1280×720 frame ≈ 2.65 MB on disk. For a
/// 60-minute test at <c>BurstIntervalSec=10</c> (~360 bursts), the total is ≈ 950 MB —
/// non-trivial but well within local-disk budgets for a measurement run. Compression
/// (PNG, JPEG) would shrink this 5-10× at the cost of pulling in an external image
/// library; the test plan §B chose against that trade. Add <c>-BmpDownscale 2</c>
/// support in Wave 6 if 720p × 360 frames becomes the bottleneck.
/// </para>
///
/// <para>
/// <b>Format.</b> 24-bit per pixel, BGR ordering (BMP's native channel order — note this
/// is the reverse of RGB which is what gstreamer-sharp's <c>videoconvert</c> emits when
/// pinned to <c>video/x-raw,format=RGB</c>). The writer swaps each pixel's R/B during
/// the copy. Rows are stored bottom-up (negative-height BITMAPINFOHEADER variant would
/// invert; we use the conventional positive-height bottom-up layout to maximise viewer
/// compatibility).
/// </para>
/// </summary>
internal static class BmpWriter
{
    /// <summary>
    /// Write <paramref name="rgbPixels"/> (length = width*height*3, RGB order) as a
    /// 24-bit BMP to <paramref name="path"/>. Overwrites any existing file at the path.
    /// </summary>
    public static void Write(string path, ReadOnlySpan<byte> rgbPixels, int width, int height)
    {
        if (rgbPixels.Length != width * height * 3)
        {
            throw new ArgumentException(
                $"RGB pixel buffer is {rgbPixels.Length} bytes; expected {width * height * 3} for {width}×{height}×3.",
                nameof(rgbPixels));
        }

        // BMP row stride is padded to a 4-byte boundary. 24-bit pixels are 3 bytes
        // wide; for widths not a multiple of 4, each row needs 1..3 bytes of zero pad.
        var bytesPerRow = width * 3;
        var rowPadding = (4 - bytesPerRow % 4) % 4;
        var paddedRowSize = bytesPerRow + rowPadding;
        var imageSize = paddedRowSize * height;
        // BITMAPFILEHEADER (14) + BITMAPINFOHEADER (40) = 54 bytes total header.
        const int HeaderSize = 14 + 40;
        var fileSize = HeaderSize + imageSize;

        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs);

        // BITMAPFILEHEADER: bfType="BM", bfSize, bfReserved1/2=0, bfOffBits=HeaderSize.
        bw.Write((byte)'B');
        bw.Write((byte)'M');
        bw.Write(fileSize);
        bw.Write((ushort)0);
        bw.Write((ushort)0);
        bw.Write(HeaderSize);

        // BITMAPINFOHEADER: biSize=40, biWidth, biHeight (positive=bottom-up),
        // biPlanes=1, biBitCount=24, biCompression=BI_RGB(0), biSizeImage,
        // biXPelsPerMeter/biYPelsPerMeter ≈ 3779 (96 DPI), biClrUsed=biClrImportant=0.
        bw.Write(40);
        bw.Write(width);
        bw.Write(height);
        bw.Write((ushort)1);
        bw.Write((ushort)24);
        bw.Write(0);
        bw.Write(imageSize);
        bw.Write(3779);
        bw.Write(3779);
        bw.Write(0);
        bw.Write(0);

        // Pixel rows, bottom-up. For each row index r (0..height-1):
        //   sourceRowStart = (height - 1 - r) * width * 3   (RGB byte triplets)
        //   write width pixels as BGR, then `rowPadding` zero bytes.
        // Allocate a single row scratch buffer to avoid per-pixel WriteByte calls.
        var rowBuffer = new byte[paddedRowSize];
        for (var r = 0; r < height; r++)
        {
            var srcRow = (height - 1 - r) * width * 3;
            for (var c = 0; c < width; c++)
            {
                var src = srcRow + c * 3;
                var dst = c * 3;
                // RGB → BGR swap on the fly.
                rowBuffer[dst + 0] = rgbPixels[src + 2];
                rowBuffer[dst + 1] = rgbPixels[src + 1];
                rowBuffer[dst + 2] = rgbPixels[src + 0];
            }
            // Padding bytes are already zero from the initial allocation; no extra
            // work needed beyond writing the slice of length paddedRowSize.
            bw.Write(rowBuffer);
        }
    }
}
