using AutoTrainer.Api.Tests.Video;
using AutoTrainer.Api.Workers;
using SkiaSharp;
using Xunit;

namespace AutoTrainer.Api.Tests.Workers;

public class PngCompletenessTests
{
    [Fact]
    public void IsComplete_WholePng_True()
    {
        var path = FramePaddingTests.WritePng(64, 48, SKColors.Red);
        try
        {
            Assert.True(PngCompleteness.IsComplete(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    // What a reader can observe of a file the producer is still appending to is exactly some prefix of it. Every
    // one of them must read as incomplete, chunk boundaries included, where a truncated file is otherwise valid.
    [Fact]
    public void IsComplete_EveryProperPrefix_False()
    {
        var source = FramePaddingTests.WritePng(64, 48, SKColors.Red);
        var partial = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.png");
        try
        {
            var bytes = File.ReadAllBytes(source);

            for (var length = 0; length < bytes.Length; length++)
            {
                File.WriteAllBytes(partial, bytes[..length]);
                Assert.False(PngCompleteness.IsComplete(partial), $"a {length}-of-{bytes.Length}-byte prefix passed");
            }
        }
        finally
        {
            File.Delete(source);
            File.Delete(partial);
        }
    }

    [Fact]
    public void IsComplete_BytesAfterIend_False()
    {
        var path = FramePaddingTests.WritePng(16, 16, SKColors.Red);
        try
        {
            File.AppendAllText(path, "x");

            Assert.False(PngCompleteness.IsComplete(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void IsComplete_NotAPng_False()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.png");
        File.WriteAllBytes(path, new byte[64]);
        try
        {
            Assert.False(PngCompleteness.IsComplete(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void IsComplete_MissingFile_False() =>
        Assert.False(PngCompleteness.IsComplete(Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.png")));
}
