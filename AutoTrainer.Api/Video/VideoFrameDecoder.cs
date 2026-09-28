namespace AutoTrainer.Api.Video;

// Padded, encoder-ready pixels. Width and Height are multiples of 16 and Bgra is tightly packed (Width * 4 per row).
internal readonly record struct DecodedFrame(byte[] Bgra, int Width, int Height);

// Only ever called on the pipeline's encode thread; implementations may keep reusable buffers between calls.
internal interface IVideoFrameDecoder
{
    // Null when the file cannot be decoded, e.g. a PNG caught mid-write.
    DecodedFrame? Decode(string path);

    // Drops reusable buffers while the feed is unwatched.
    void Release();
}

internal static class FramePadding
{
    // VP8Codec.EncodeVideo throws NotSupportedException unless both dimensions are positive multiples of 16, and
    // does no padding of its own. 1080 is not a multiple of 16, so a native 1080p source must be padded.
    public static int Pad16(int value)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
        return (value + 15) / 16 * 16;
    }
}

// Scales by an integer factor, then pads rather than crops: every source row is kept, with black rows added at
// the bottom.
internal sealed class SkiaFrameDecoder(int downscaleFactor) : IVideoFrameDecoder
{
    private readonly int _factor = Math.Max(1, downscaleFactor);

    // Mipmapped linear sampling averages over the whole footprint of each output pixel. Plain linear sampling
    // reads only a 2x2 neighbourhood, so at a 4x reduction it skips most source pixels and fine detail aliases.
    private readonly SKSamplingOptions _sampling = downscaleFactor > 1
        ? new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear)
        : new SKSamplingOptions(SKFilterMode.Nearest);

    private SKBitmap? _padded;

    public DecodedFrame? Decode(string path)
    {
        // Explicit sharing: a bare SKBitmap.Decode(path) can race the producer still holding the file.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var source = SKBitmap.Decode(stream);

        if (source is null || source.Width <= 0 || source.Height <= 0)
        {
            return null;
        }

        // Rounded up so a dimension smaller than the factor still yields one pixel.
        var scaledWidth = (source.Width + _factor - 1) / _factor;
        var scaledHeight = (source.Height + _factor - 1) / _factor;
        var width = FramePadding.Pad16(scaledWidth);
        var height = FramePadding.Pad16(scaledHeight);

        if (_padded is null || _padded.Width != width || _padded.Height != height)
        {
            _padded?.Dispose();

            // Bgra8888 explicitly: the platform default colour type is not guaranteed, and handing the encoder
            // RGBA labelled as BGRA silently swaps red and blue.
            _padded = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        }

        using (var canvas = new SKCanvas(_padded))
        {
            canvas.Clear(SKColors.Black);
            canvas.DrawBitmap(source, new SKRect(0, 0, scaledWidth, scaledHeight), _sampling, null);
        }

        return new DecodedFrame(PackedPixels(_padded), width, height);
    }

    public void Release()
    {
        _padded?.Dispose();
        _padded = null;
    }

    private static byte[] PackedPixels(SKBitmap bitmap)
    {
        var rowBytes = bitmap.Width * 4;
        var pixels = bitmap.GetPixelSpan();

        if (bitmap.RowBytes == rowBytes)
        {
            return pixels.ToArray();
        }

        var packed = new byte[rowBytes * bitmap.Height];
        for (var y = 0; y < bitmap.Height; y++)
        {
            pixels.Slice(y * bitmap.RowBytes, rowBytes).CopyTo(packed.AsSpan(y * rowBytes));
        }

        return packed;
    }
}
