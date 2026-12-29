namespace LeoAccess.Media.WebRtc;

/// <summary>
/// Converts BGRA desktop frames to even-dimension I420 (YUV420p) buffers suitable for WebRTC VP8 encoding,
/// supporting arbitrary row stride and aspect-preserving downscaling.
/// </summary>
public static class VideoFrameConverter
{
    public static (int Width, int Height) ComputeScaledDimensions(
        int sourceWidth,
        int sourceHeight,
        int maxWidth,
        int maxHeight,
        int alignment = 2)
    {
        if (sourceWidth <= 0)
            throw new ArgumentOutOfRangeException(nameof(sourceWidth), "Source width must be positive.");
        if (sourceHeight <= 0)
            throw new ArgumentOutOfRangeException(nameof(sourceHeight), "Source height must be positive.");
        if (alignment < 2 || (alignment & 1) != 0)
            throw new ArgumentOutOfRangeException(nameof(alignment), "Alignment must be an even integer >= 2.");

        var boundW = maxWidth > 0 ? maxWidth : sourceWidth;
        var boundH = maxHeight > 0 ? maxHeight : sourceHeight;

        var scale = Math.Min(1.0, Math.Min((double)boundW / sourceWidth, (double)boundH / sourceHeight));
        var scaledW = (int)Math.Floor(sourceWidth * scale);
        var scaledH = (int)Math.Floor(sourceHeight * scale);

        // Align down to macroblock boundary (default 16 for Vpx.Net.VP8Codec, minimum 2/alignment).
        var alignedW = Math.Max(alignment, (scaledW / alignment) * alignment);
        var alignedH = Math.Max(alignment, (scaledH / alignment) * alignment);
        return (alignedW, alignedH);
    }

    public static int GetI420BufferSize(int width, int height)
    {
        if (width <= 0 || (width & 1) != 0)
            throw new ArgumentOutOfRangeException(nameof(width), "I420 width must be a positive even integer.");
        if (height <= 0 || (height & 1) != 0)
            throw new ArgumentOutOfRangeException(nameof(height), "I420 height must be a positive even integer.");

        return (width * height * 3) / 2;
    }

    public static byte[] ConvertBgraToI420(VideoFrame frame, int maxWidth = 0, int maxHeight = 0)
    {
        ArgumentNullException.ThrowIfNull(frame);
        var (targetW, targetH) = ComputeScaledDimensions(frame.Width, frame.Height, maxWidth, maxHeight);
        var output = new byte[GetI420BufferSize(targetW, targetH)];
        ConvertBgraToI420(frame, targetW, targetH, output);
        return output;
    }

    public static int ConvertBgraToI420(
        VideoFrame frame,
        int targetWidth,
        int targetHeight,
        Span<byte> destination)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.Width <= 0 || frame.Height <= 0)
            throw new ArgumentException("Frame dimensions must be positive.", nameof(frame));

        var requiredSize = GetI420BufferSize(targetWidth, targetHeight);
        if (destination.Length < requiredSize)
            throw new ArgumentException($"Destination span ({destination.Length} bytes) is smaller than required I420 buffer ({requiredSize} bytes).", nameof(destination));

        var stride = frame.EffectiveStride;
        var minRowBytes = frame.Width * 4;
        if (stride < minRowBytes)
            throw new ArgumentException($"Frame stride {stride} is smaller than minimum BGRA row width {minRowBytes}.", nameof(frame));

        var minBufferBytes = (frame.Height - 1) * stride + minRowBytes;
        if (frame.BgraData.Length < minBufferBytes)
            throw new ArgumentException($"Frame BGRA buffer ({frame.BgraData.Length} bytes) is shorter than expected ({minBufferBytes} bytes).", nameof(frame));

        var src = frame.BgraData.Span;
        var yPlaneSize = targetWidth * targetHeight;
        var uvWidth = targetWidth / 2;
        var uvHeight = targetHeight / 2;
        var uOffset = yPlaneSize;
        var vOffset = yPlaneSize + (uvWidth * uvHeight);

        var ySpan = destination[..yPlaneSize];
        var uSpan = destination.Slice(uOffset, uvWidth * uvHeight);
        var vSpan = destination.Slice(vOffset, uvWidth * uvHeight);

        var sameSize = targetWidth == frame.Width && targetHeight == frame.Height;

        if (sameSize)
        {
            for (var y = 0; y < targetHeight; y += 2)
            {
                var row0 = src.Slice(y * stride, minRowBytes);
                var row1 = src.Slice((y + 1) * stride, minRowBytes);
                var yOut0 = ySpan.Slice(y * targetWidth, targetWidth);
                var yOut1 = ySpan.Slice((y + 1) * targetWidth, targetWidth);
                var uvRow = (y / 2) * uvWidth;

                for (var x = 0; x < targetWidth; x += 2)
                {
                    var p00 = x * 4;
                    var p01 = p00 + 4;

                    int b00 = row0[p00], g00 = row0[p00 + 1], r00 = row0[p00 + 2];
                    int b01 = row0[p01], g01 = row0[p01 + 1], r01 = row0[p01 + 2];
                    int b10 = row1[p00], g10 = row1[p00 + 1], r10 = row1[p00 + 2];
                    int b11 = row1[p01], g11 = row1[p01 + 1], r11 = row1[p01 + 2];

                    yOut0[x] = RgbToY(r00, g00, b00);
                    yOut0[x + 1] = RgbToY(r01, g01, b01);
                    yOut1[x] = RgbToY(r10, g10, b10);
                    yOut1[x + 1] = RgbToY(r11, g11, b11);

                    var avgR = (r00 + r01 + r10 + r11 + 2) >> 2;
                    var avgG = (g00 + g01 + g10 + g11 + 2) >> 2;
                    var avgB = (b00 + b01 + b10 + b11 + 2) >> 2;

                    var uvIdx = uvRow + (x >> 1);
                    uSpan[uvIdx] = RgbToU(avgR, avgG, avgB);
                    vSpan[uvIdx] = RgbToV(avgR, avgG, avgB);
                }
            }
        }
        else
        {
            var srcWidth = frame.Width;
            var srcHeight = frame.Height;
            var scaleX = (double)srcWidth / targetWidth;
            var scaleY = (double)srcHeight / targetHeight;

            for (var y = 0; y < targetHeight; y += 2)
            {
                var sy0f = y * scaleY;
                var sy1f = (y + 1) * scaleY;
                var y0a = Math.Clamp((int)sy0f, 0, srcHeight - 1);
                var y0b = Math.Clamp(y0a + 1, 0, srcHeight - 1);
                var y1a = Math.Clamp((int)sy1f, 0, srcHeight - 1);
                var y1b = Math.Clamp(y1a + 1, 0, srcHeight - 1);

                var row0a = src.Slice(y0a * stride, minRowBytes);
                var row0b = src.Slice(y0b * stride, minRowBytes);
                var row1a = src.Slice(y1a * stride, minRowBytes);
                var row1b = src.Slice(y1b * stride, minRowBytes);

                var yOut0 = ySpan.Slice(y * targetWidth, targetWidth);
                var yOut1 = ySpan.Slice((y + 1) * targetWidth, targetWidth);
                var uvRow = (y / 2) * uvWidth;

                for (var x = 0; x < targetWidth; x += 2)
                {
                    var x0a = Math.Clamp((int)(x * scaleX), 0, srcWidth - 1);
                    var x0b = Math.Clamp(x0a + 1, 0, srcWidth - 1);
                    var x1a = Math.Clamp((int)((x + 1) * scaleX), 0, srcWidth - 1);
                    var x1b = Math.Clamp(x1a + 1, 0, srcWidth - 1);

                    // 2x2 area-averaged sampling preserves thin text stems and 1px UI lines during downscale.
                    int p00a = x0a * 4, p00b = x0b * 4;
                    int p01a = x1a * 4, p01b = x1b * 4;

                    int b00 = (row0a[p00a] + row0a[p00b] + row0b[p00a] + row0b[p00b] + 2) >> 2;
                    int g00 = (row0a[p00a + 1] + row0a[p00b + 1] + row0b[p00a + 1] + row0b[p00b + 1] + 2) >> 2;
                    int r00 = (row0a[p00a + 2] + row0a[p00b + 2] + row0b[p00a + 2] + row0b[p00b + 2] + 2) >> 2;

                    int b01 = (row0a[p01a] + row0a[p01b] + row0b[p01a] + row0b[p01b] + 2) >> 2;
                    int g01 = (row0a[p01a + 1] + row0a[p01b + 1] + row0b[p01a + 1] + row0b[p01b + 1] + 2) >> 2;
                    int r01 = (row0a[p01a + 2] + row0a[p01b + 2] + row0b[p01a + 2] + row0b[p01b + 2] + 2) >> 2;

                    int b10 = (row1a[p00a] + row1a[p00b] + row1b[p00a] + row1b[p00b] + 2) >> 2;
                    int g10 = (row1a[p00a + 1] + row1a[p00b + 1] + row1b[p00a + 1] + row1b[p00b + 1] + 2) >> 2;
                    int r10 = (row1a[p00a + 2] + row1a[p00b + 2] + row1b[p00a + 2] + row1b[p00b + 2] + 2) >> 2;

                    int b11 = (row1a[p01a] + row1a[p01b] + row1b[p01a] + row1b[p01b] + 2) >> 2;
                    int g11 = (row1a[p01a + 1] + row1a[p01b + 1] + row1b[p01a + 1] + row1b[p01b + 1] + 2) >> 2;
                    int r11 = (row1a[p01a + 2] + row1a[p01b + 2] + row1b[p01a + 2] + row1b[p01b + 2] + 2) >> 2;

                    yOut0[x] = RgbToY(r00, g00, b00);
                    yOut0[x + 1] = RgbToY(r01, g01, b01);
                    yOut1[x] = RgbToY(r10, g10, b10);
                    yOut1[x + 1] = RgbToY(r11, g11, b11);

                    var avgR = (r00 + r01 + r10 + r11 + 2) >> 2;
                    var avgG = (g00 + g01 + g10 + g11 + 2) >> 2;
                    var avgB = (b00 + b01 + b10 + b11 + 2) >> 2;

                    var uvIdx = uvRow + (x >> 1);
                    uSpan[uvIdx] = RgbToU(avgR, avgG, avgB);
                    vSpan[uvIdx] = RgbToV(avgR, avgG, avgB);
                }
            }
        }

        return requiredSize;
    }

    /// <summary>
    /// Row-parallel conversion used by the live encoder. Writes exactly the same
    /// I420 bytes as <see cref="ConvertBgraToI420(VideoFrame,int,int,Span{byte})"/>,
    /// but splits independent row pairs across the thread pool for large frames.
    /// </summary>
    public static int ConvertBgraToI420(
        VideoFrame frame,
        int targetWidth,
        int targetHeight,
        byte[] destination)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(destination);
        if (frame.Width <= 0 || frame.Height <= 0)
            throw new ArgumentException("Frame dimensions must be positive.", nameof(frame));

        var requiredSize = GetI420BufferSize(targetWidth, targetHeight);
        if (destination.Length < requiredSize)
            throw new ArgumentException($"Destination buffer ({destination.Length} bytes) is smaller than required I420 buffer ({requiredSize} bytes).", nameof(destination));

        var stride = frame.EffectiveStride;
        var minRowBytes = frame.Width * 4;
        if (stride < minRowBytes)
            throw new ArgumentException($"Frame stride {stride} is smaller than minimum BGRA row width {minRowBytes}.", nameof(frame));

        var minBufferBytes = (frame.Height - 1) * stride + minRowBytes;
        if (frame.BgraData.Length < minBufferBytes)
            throw new ArgumentException($"Frame BGRA buffer ({frame.BgraData.Length} bytes) is shorter than expected ({minBufferBytes} bytes).", nameof(frame));

        if (targetWidth * targetHeight < 640 * 360
            || !System.Runtime.InteropServices.MemoryMarshal.TryGetArray(frame.BgraData, out var sourceSegment)
            || sourceSegment.Array is null)
        {
            return ConvertBgraToI420(frame, targetWidth, targetHeight, destination.AsSpan(0, requiredSize));
        }

        var src = sourceSegment.Array;
        var srcOffset = sourceSegment.Offset;
        var yPlaneSize = targetWidth * targetHeight;
        var uvWidth = targetWidth / 2;
        var uvHeight = targetHeight / 2;
        var uOffset = yPlaneSize;
        var vOffset = yPlaneSize + (uvWidth * uvHeight);
        var sameSize = targetWidth == frame.Width && targetHeight == frame.Height;

        if (sameSize)
        {
            Parallel.For(0, targetHeight / 2, pair =>
            {
                var y = pair * 2;
                var row0 = srcOffset + (y * stride);
                var row1 = srcOffset + ((y + 1) * stride);
                var yOut0 = y * targetWidth;
                var yOut1 = (y + 1) * targetWidth;
                var uvRow = (y / 2) * uvWidth;

                for (var x = 0; x < targetWidth; x += 2)
                {
                    var p00 = row0 + (x * 4);
                    var p01 = p00 + 4;
                    var q00 = row1 + (x * 4);
                    var q01 = q00 + 4;

                    int b00 = src[p00], g00 = src[p00 + 1], r00 = src[p00 + 2];
                    int b01 = src[p01], g01 = src[p01 + 1], r01 = src[p01 + 2];
                    int b10 = src[q00], g10 = src[q00 + 1], r10 = src[q00 + 2];
                    int b11 = src[q01], g11 = src[q01 + 1], r11 = src[q01 + 2];

                    destination[yOut0 + x] = RgbToY(r00, g00, b00);
                    destination[yOut0 + x + 1] = RgbToY(r01, g01, b01);
                    destination[yOut1 + x] = RgbToY(r10, g10, b10);
                    destination[yOut1 + x + 1] = RgbToY(r11, g11, b11);

                    var avgR = (r00 + r01 + r10 + r11 + 2) >> 2;
                    var avgG = (g00 + g01 + g10 + g11 + 2) >> 2;
                    var avgB = (b00 + b01 + b10 + b11 + 2) >> 2;

                    var uvIdx = uvRow + (x >> 1);
                    destination[uOffset + uvIdx] = RgbToU(avgR, avgG, avgB);
                    destination[vOffset + uvIdx] = RgbToV(avgR, avgG, avgB);
                }
            });
        }
        else
        {
            var srcWidth = frame.Width;
            var srcHeight = frame.Height;
            var scaleX = (double)srcWidth / targetWidth;
            var scaleY = (double)srcHeight / targetHeight;

            Parallel.For(0, targetHeight / 2, pair =>
            {
                var y = pair * 2;
                var sy0f = y * scaleY;
                var sy1f = (y + 1) * scaleY;
                var y0a = Math.Clamp((int)sy0f, 0, srcHeight - 1);
                var y0b = Math.Clamp(y0a + 1, 0, srcHeight - 1);
                var y1a = Math.Clamp((int)sy1f, 0, srcHeight - 1);
                var y1b = Math.Clamp(y1a + 1, 0, srcHeight - 1);

                var row0a = srcOffset + (y0a * stride);
                var row0b = srcOffset + (y0b * stride);
                var row1a = srcOffset + (y1a * stride);
                var row1b = srcOffset + (y1b * stride);

                var yOut0 = y * targetWidth;
                var yOut1 = (y + 1) * targetWidth;
                var uvRow = (y / 2) * uvWidth;

                for (var x = 0; x < targetWidth; x += 2)
                {
                    var x0a = Math.Clamp((int)(x * scaleX), 0, srcWidth - 1);
                    var x0b = Math.Clamp(x0a + 1, 0, srcWidth - 1);
                    var x1a = Math.Clamp((int)((x + 1) * scaleX), 0, srcWidth - 1);
                    var x1b = Math.Clamp(x1a + 1, 0, srcWidth - 1);

                    int p00a = x0a * 4, p00b = x0b * 4;
                    int p01a = x1a * 4, p01b = x1b * 4;

                    int b00 = (src[row0a + p00a] + src[row0a + p00b] + src[row0b + p00a] + src[row0b + p00b] + 2) >> 2;
                    int g00 = (src[row0a + p00a + 1] + src[row0a + p00b + 1] + src[row0b + p00a + 1] + src[row0b + p00b + 1] + 2) >> 2;
                    int r00 = (src[row0a + p00a + 2] + src[row0a + p00b + 2] + src[row0b + p00a + 2] + src[row0b + p00b + 2] + 2) >> 2;

                    int b01 = (src[row0a + p01a] + src[row0a + p01b] + src[row0b + p01a] + src[row0b + p01b] + 2) >> 2;
                    int g01 = (src[row0a + p01a + 1] + src[row0a + p01b + 1] + src[row0b + p01a + 1] + src[row0b + p01b + 1] + 2) >> 2;
                    int r01 = (src[row0a + p01a + 2] + src[row0a + p01b + 2] + src[row0b + p01a + 2] + src[row0b + p01b + 2] + 2) >> 2;

                    int b10 = (src[row1a + p00a] + src[row1a + p00b] + src[row1b + p00a] + src[row1b + p00b] + 2) >> 2;
                    int g10 = (src[row1a + p00a + 1] + src[row1a + p00b + 1] + src[row1b + p00a + 1] + src[row1b + p00b + 1] + 2) >> 2;
                    int r10 = (src[row1a + p00a + 2] + src[row1a + p00b + 2] + src[row1b + p00a + 2] + src[row1b + p00b + 2] + 2) >> 2;

                    int b11 = (src[row1a + p01a] + src[row1a + p01b] + src[row1b + p01a] + src[row1b + p01b] + 2) >> 2;
                    int g11 = (src[row1a + p01a + 1] + src[row1a + p01b + 1] + src[row1b + p01a + 1] + src[row1b + p01b + 1] + 2) >> 2;
                    int r11 = (src[row1a + p01a + 2] + src[row1a + p01b + 2] + src[row1b + p01a + 2] + src[row1b + p01b + 2] + 2) >> 2;

                    destination[yOut0 + x] = RgbToY(r00, g00, b00);
                    destination[yOut0 + x + 1] = RgbToY(r01, g01, b01);
                    destination[yOut1 + x] = RgbToY(r10, g10, b10);
                    destination[yOut1 + x + 1] = RgbToY(r11, g11, b11);

                    var avgR = (r00 + r01 + r10 + r11 + 2) >> 2;
                    var avgG = (g00 + g01 + g10 + g11 + 2) >> 2;
                    var avgB = (b00 + b01 + b10 + b11 + 2) >> 2;

                    var uvIdx = uvRow + (x >> 1);
                    destination[uOffset + uvIdx] = RgbToU(avgR, avgG, avgB);
                    destination[vOffset + uvIdx] = RgbToV(avgR, avgG, avgB);
                }
            });
        }

        return requiredSize;
    }

    // Full-range YUV matrix matching Vpx.Net.VP8Codec DecodeVideo(VideoPixelFormatsEnum.Bgr):
    // preserves true black (0,0,0), true white (255,255,255), neutral greys (U=V=128), and accurate desktop colours.
    private static byte RgbToY(int r, int g, int b)
    {
        var y = (77 * r + 150 * g + 29 * b + 128) >> 8;
        return (byte)Math.Clamp(y, 0, 255);
    }

    private static byte RgbToU(int r, int g, int b)
    {
        var u = ((-38 * r - 74 * g + 112 * b + 128) >> 8) + 128;
        return (byte)Math.Clamp(u, 0, 255);
    }

    private static byte RgbToV(int r, int g, int b)
    {
        var v = ((157 * r - 132 * g - 25 * b + 128) >> 8) + 128;
        return (byte)Math.Clamp(v, 0, 255);
    }
}
