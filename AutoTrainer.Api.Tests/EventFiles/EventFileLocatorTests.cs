using AutoTrainer.Api.EventFiles;
using Xunit;

namespace AutoTrainer.Api.Tests.EventFiles;

public sealed class EventFileLocatorTests : IDisposable
{
    private static readonly DateOnly Day = new(2026, 11, 11);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "atlocate-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private string Device(string name)
    {
        var path = Path.Combine(_root, "20261111", name);
        Directory.CreateDirectory(path);
        return path;
    }

    [Fact]
    public void DeviceDirectory_IsMatchedIgnoringCase()
    {
        var device = Device("AGX003");

        Assert.Equal(device, EventFileLocator.FindDeviceDirectory(_root, Day, "agx003"));
        Assert.True(EventFileLocator.TryFindDeviceDirectory(_root, Day, "agx003", out var found));
        Assert.Equal(device, found);
    }

    [Fact]
    public void MissingRootDayOrDevice_ThrowsWithThePath_AndTryReturnsFalse()
    {
        Assert.Contains(_root, Assert.Throws<EventLoadException>(() =>
            EventFileLocator.FindDeviceDirectory(_root, Day, "agx003")).Message);

        Directory.CreateDirectory(_root);
        Assert.Contains("20261111", Assert.Throws<EventLoadException>(() =>
            EventFileLocator.FindDeviceDirectory(_root, Day, "agx003")).Message);

        Device("agx002");
        Assert.Contains("agx003", Assert.Throws<EventLoadException>(() =>
            EventFileLocator.FindDeviceDirectory(_root, Day, "agx003")).Message);

        Assert.False(EventFileLocator.TryFindDeviceDirectory(_root, Day, "agx003", out _));
        Assert.False(EventFileLocator.TryFindDeviceDirectory(_root, Day.AddDays(1), "agx002", out _));
    }

    [Fact]
    public void HourFiles_AreMatchedByName()
    {
        var device = Device("agx003");
        foreach (var name in new[]
                 {
                     "20261111_AGX003_h00_events.csv", "20261111_agx003_h13_events.csv", "20261110_agx003_h01_events.csv",
                     "20261111_agx002_h02_events.csv", "20261111_agx003_h03_cage.csv", "20261111_agx003_h24_events.csv"
                 })
            File.WriteAllText(Path.Combine(device, name), "");

        var files = EventFileLocator.FindHourFiles(device, Day, "agx003");

        Assert.Equal([0, 13], files.Keys);
        Assert.EndsWith("20261111_AGX003_h00_events.csv", files[0]);
    }
}
