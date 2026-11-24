using System.Globalization;
using AutoTrainer.Api.ApiTypes;
using AutoTrainer.Api.EventFiles;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Xunit;

namespace AutoTrainer.Api.Tests.EventFiles;

public class LoadEventsJobTests
{
    private static EventLoadResult Result(DateOnly day) =>
        new(day, "agx003", "/d", [], [], new Dictionary<ApiEventKind, EventKindCounts>(), 0, [], [], [], true);

    private static (LoadEventsJob Job, Mock<IEventFileLoader> Loader) Build(DateTimeOffset utcNow)
    {
        var time = new FakeTimeProvider(utcNow);
        time.SetLocalTimeZone(EventFileFixture.Denver);
        var loader = new Mock<IEventFileLoader>();
        loader.Setup(l => l.LoadAsync(It.IsAny<EventLoadRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((EventLoadRequest r, CancellationToken _) => Result(r.Day));
        return (new LoadEventsJob(loader.Object, time, NullLogger<LoadEventsJob>.Instance), loader);
    }

    [Theory]
    [InlineData("2026-11-24T11:00:00Z", "2026-11-23")]   // 04:00 MST
    [InlineData("2026-07-15T11:00:00Z", "2026-07-14")]   // 05:00 MDT
    public async Task LoadsThePreviousDeviceLocalDay_AsTheJob(string utcNow, string expected)
    {
        var (job, loader) = Build(DateTimeOffset.Parse(utcNow, CultureInfo.InvariantCulture));

        await job.RunAsync(CancellationToken.None);

        loader.Verify(l => l.LoadAsync(new EventLoadRequest(DateOnly.Parse(expected, CultureInfo.InvariantCulture), "job"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task EventLoadException_IsLogged_AnythingElsePropagates()
    {
        var (job, loader) = Build(DateTimeOffset.Parse("2026-11-24T11:00:00Z", CultureInfo.InvariantCulture));
        loader.Setup(l => l.LoadAsync(It.IsAny<EventLoadRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new EventLoadException("no files"));
        await job.RunAsync(CancellationToken.None);

        loader.Setup(l => l.LoadAsync(It.IsAny<EventLoadRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("boom"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => job.RunAsync(CancellationToken.None));
    }
}
