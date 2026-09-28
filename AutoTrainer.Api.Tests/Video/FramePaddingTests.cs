using AutoTrainer.Api.Video;
using SkiaSharp;
using Xunit;

namespace AutoTrainer.Api.Tests.Video;

public class FramePaddingTests
{
    [Theory]
    [InlineData(1920)]
    [InlineData(480)]
    [InlineData(16)]
    public void Pad16_ExactMultiple_ReturnsSameValue(int value) => Assert.Equal(value, FramePadding.Pad16(value));

    [Theory]
    [InlineData(1080, 1088)]
    [InlineData(1, 16)]
    [InlineData(17, 32)]
    public void Pad16_NonMultiple_RoundsUp(int value, int expected) =>
        Assert.Equal(expected, FramePadding.Pad16(value));

    // The codec throws NotSupportedException on non-positive dimensions, so padding refuses them first.
    [Theory]
    [InlineData(0)]
    [InlineData(-16)]
    public void Pad16_NonPositive_IsRejectedBeforeEncode(int value) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => FramePadding.Pad16(value));

    [Fact]
    public void SkiaFrameDecoder_1080pSource_PadsTo1088WithBlackRows()
    {
        var path = WritePng(1920, 1080, SKColors.Red);
        try
        {
            var decoder = new SkiaFrameDecoder(1);

            var frame = decoder.Decode(path);
            decoder.Release();

            Assert.NotNull(frame);
            Assert.Equal(1920, frame.Value.Width);
            Assert.Equal(1088, frame.Value.Height);
            Assert.Equal(1920 * 1088 * 4, frame.Value.Bgra.Length);

            // BGRA byte order: a red source pixel must arrive as B=0, G=0, R=255.
            Assert.Equal([0, 0, 255, 255], frame.Value.Bgra[..4]);

            var lastRow = (1087 * 1920) * 4;
            Assert.Equal([0, 0, 0, 255], frame.Value.Bgra[lastRow..(lastRow + 4)]);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void SkiaFrameDecoder_NotAnImage_ReturnsNull()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.png");
        File.WriteAllBytes(path, [0x89, 0x50, 0x4E, 0x47]);
        try
        {
            Assert.Null(new SkiaFrameDecoder(1).Decode(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void SkiaFrameDecoder_Downscale4_1080pSource_ScalesTo480x270PaddedTo272()
    {
        var path = WritePng(1920, 1080, SKColors.Red);
        try
        {
            var decoder = new SkiaFrameDecoder(4);

            var frame = decoder.Decode(path);
            decoder.Release();

            Assert.NotNull(frame);
            Assert.Equal(480, frame.Value.Width);
            Assert.Equal(272, frame.Value.Height);
            Assert.Equal(480 * 272 * 4, frame.Value.Bgra.Length);

            Assert.Equal([0, 0, 255, 255], frame.Value.Bgra[..4]);

            // Row 269 is the last scaled source row; 270 and 271 are padding.
            var lastSourceRow = 269 * 480 * 4;
            Assert.Equal([0, 0, 255, 255], frame.Value.Bgra[lastSourceRow..(lastSourceRow + 4)]);
            var firstPaddingRow = 270 * 480 * 4;
            Assert.Equal([0, 0, 0, 255], frame.Value.Bgra[firstPaddingRow..(firstPaddingRow + 4)]);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // Averaging rather than point sampling: a one-pixel checkerboard reduced 4x must come out an even grey, where
    // nearest or plain linear sampling would land on one colour or alias into a pattern.
    [Fact]
    public void SkiaFrameDecoder_Downscale4_AveragesFineDetail()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.png");
        using (var bitmap = new SKBitmap(64, 64))
        {
            for (var y = 0; y < 64; y++)
            for (var x = 0; x < 64; x++)
            {
                bitmap.SetPixel(x, y, (x + y) % 2 == 0 ? SKColors.White : SKColors.Black);
            }

            using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            using var file = File.Create(path);
            data.SaveTo(file);
        }

        try
        {
            var frame = new SkiaFrameDecoder(4).Decode(path);

            Assert.NotNull(frame);
            Assert.Equal(16, frame.Value.Width);
            var centre = (8 * 16 + 8) * 4;
            Assert.InRange(frame.Value.Bgra[centre], 96, 160);
        }
        finally
        {
            File.Delete(path);
        }
    }

    internal static string WritePng(int width, int height, SKColor color)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.png");
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(color);
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        using var file = File.Create(path);
        data.SaveTo(file);
        return path;
    }
}
