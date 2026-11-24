using AutoTrainer.Api.ApiTypes;
using AutoTrainer.Api.Contracts;
using AutoTrainer.Api.Endpoints;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AutoTrainer.Api.Tests.Endpoints;

public class ReportEndpointsTests : IDisposable
{
    private static readonly DateOnly Nov4 = new(2026, 11, 4);

    private static readonly HeadFixationSummaryDto Zero = new(0, 0, 0, null, 0, null, null, null, 0);

    private readonly ReportTestRig _rig = new(ReportTestRig.UtcMinus7);

    // 10:00 local (UTC-7) on 2026-11-04, plus an offset.
    private static DateTime At(int minutes, double seconds = 0) =>
        new DateTime(2026, 11, 4, 17, 0, 0, DateTimeKind.Utc).AddMinutes(minutes).AddSeconds(seconds);

    private Task Success(string animal, string session, int minutes) =>
        _rig.AttemptAsync(animal, session, At(minutes), At(minutes, 241), At(minutes, 255));

    [Theory]
    [InlineData(1, 1, 1, null)]
    [InlineData(2026, 1, 1, "9999-12-31")]
    public async Task UnrepresentableDates_Return400BeforeTouchingCollaborators(int year, int month, int day, string? end)
    {
        var result = await ReportEndpoints.GetHeadFixationReport(new DateOnly(year, month, day),
            end is null ? null : DateOnly.Parse(end), animal: null, device: null!, animalStore: null!,
            deviceStore: null!, storage: null!, new FakeTimeProvider(), CancellationToken.None);

        Assert.IsType<BadRequest<string>>(result);
    }

    [Fact]
    public async Task LongRange_IsNotCapped()
    {
        var report = await _rig.GetOkAsync(new DateOnly(2025, 1, 1), new DateOnly(2026, 12, 31));

        Assert.Equal(730, report.Days.Count);
    }

    [Fact]
    public async Task InvalidIdentifier_Returns400()
    {
        Assert.IsType<BadRequest<string>>(await _rig.GetAsync(Nov4, animal: "a/b"));
    }

    [Fact]
    public async Task UnknownIdentifier_Returns404()
    {
        Assert.IsType<NotFound<string>>(await _rig.GetAsync(Nov4, animal: "nobody"));
    }

    [Fact]
    public async Task NoSelection_ReturnsTheEmptyShape()
    {
        var report = await _rig.GetOkAsync(Nov4, new DateOnly(2026, 11, 6));

        Assert.Empty(report.Attempts);
        Assert.Equal(Zero, report.Summary);
        Assert.Equal(3, report.Days.Count);
        Assert.All(report.Days, d => Assert.Equal(Zero, d.Summary));
        Assert.Null(report.Animals);
    }

    [Fact]
    public async Task SelectedAnimal_ReturnsOnlyItsRows_WithItsRegistryName()
    {
        await _rig.SelectAsync("m1", "Lingo001");
        await Success("m1", "a1", 0);
        await Success("m2", "b1", 10);

        var report = await _rig.GetOkAsync(Nov4);

        var row = Assert.Single(report.Attempts);
        Assert.Equal("m1", row.AnimalIdentifier);
        Assert.Equal("Lingo001", row.AnimalName);
        Assert.Null(report.Animals);
    }

    [Fact]
    public async Task ProvidedIdentifier_OverridesTheSelection()
    {
        await _rig.SelectAsync("m1", "Lingo001");
        await Success("m1", "a1", 0);
        await Success("m2", "b1", 10);

        var report = await _rig.GetOkAsync(Nov4, animal: "m2");

        var row = Assert.Single(report.Attempts);
        Assert.Equal("m2", row.AnimalIdentifier);
        Assert.Null(row.AnimalName);
    }

    [Theory]
    [InlineData("all")]
    [InlineData("ALL")]
    public async Task All_CoversEveryAnimal(string token)
    {
        await Success("m1", "a1", 0);
        await Success("m2", "b1", 10);
        await Success("m1", "a2", 20);
        await _rig.DeviceStore.SetAnimalNameAsync("m1", "Lingo001", TestEvents.Next());
        await _rig.DeviceStore.SetAnimalNameAsync("m2", "Lingo002", TestEvents.Next());
        await _rig.AnimalStore.EnsureAnimalDatabaseAsync("m3");
        await _rig.DeviceStore.SetAnimalNameAsync("m3", "Aardvark", TestEvents.Next());

        var report = await _rig.GetOkAsync(Nov4, animal: token);

        Assert.Equal(["m1", "m2", "m1"], report.Attempts.Select(a => a.AnimalIdentifier));
        Assert.Equal(3, report.Summary.AttemptCount);
        Assert.Equal(["m1", "m2"], report.Animals!.Select(a => a.AnimalIdentifier));
        Assert.Equal([2, 1], report.Animals!.Select(a => a.Summary.AttemptCount));
        Assert.Equal("Lingo002", report.Animals![1].AnimalName);
    }

    [Fact]
    public async Task OmittedStart_DefaultsToTheDeviceDay()
    {
        await _rig.RaiseAsync(ApiEventKind.SystemStatus, new ApiSystemStatus
        {
            Animal = new ApiAnimalStatus { Identifier = "m1", Name = "Lingo001" },
            Project = new ApiProjectStatus { DayPath = "/home/autotrainer/Documents/RawDataLocal/20261104/agx002" }
        });

        var report = await _rig.GetOkAsync(start: null, animal: "all");

        Assert.Equal(Nov4, report.Start);
        Assert.Equal(Nov4, report.End);
    }

    [Fact]
    public async Task OmittedStart_WithNoDeviceDay_DefaultsToTheLocalDate()
    {
        // The rig's clock is 2026-11-20 18:00Z, 11:00 local.
        var report = await _rig.GetOkAsync(start: null);

        Assert.Equal(new DateOnly(2026, 11, 20), report.Start);
        Assert.Equal(report.Start, report.End);
    }

    [Fact]
    public async Task ReversedDates_AreSwapped()
    {
        var report = await _rig.GetOkAsync(new DateOnly(2026, 11, 6), Nov4);

        Assert.Equal(Nov4, report.Start);
        Assert.Equal(new DateOnly(2026, 11, 6), report.End);
    }

    public void Dispose()
    {
        _rig.Dispose();
        GC.SuppressFinalize(this);
    }
}
