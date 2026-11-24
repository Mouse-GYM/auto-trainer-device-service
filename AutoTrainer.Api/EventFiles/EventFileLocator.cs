using System.Text.RegularExpressions;

namespace AutoTrainer.Api.EventFiles;

// Finds <root>/<yyyyMMdd>/<device id>/<yyyyMMdd>_<device id>_hHH_events.csv the way DataWatcherService.ScanAsync
// finds the device directory: the date folder by name, the device folder by a case-insensitive name match.
internal static partial class EventFileLocator
{
    public static string FindDeviceDirectory(string root, DateOnly day, string deviceId)
    {
        if (!Directory.Exists(root))
            throw new EventLoadException($"The data root '{root}' does not exist.");

        var datePath = Path.Combine(root, day.ToString("yyyyMMdd", CultureInfo.InvariantCulture));
        if (!Directory.Exists(datePath))
            throw new EventLoadException($"The day directory '{datePath}' does not exist.");

        return FindDevice(datePath, deviceId)
            ?? throw new EventLoadException($"No '{deviceId}' device directory under '{datePath}'.");
    }

    public static bool TryFindDeviceDirectory(string root, DateOnly day, string deviceId, out string? directory)
    {
        var datePath = Path.Combine(root, day.ToString("yyyyMMdd", CultureInfo.InvariantCulture));
        directory = Directory.Exists(datePath) ? FindDevice(datePath, deviceId) : null;
        return directory is not null;
    }

    // Hour -> file, for the files of this day and device.
    public static IReadOnlyDictionary<int, string> FindHourFiles(string deviceDirectory, DateOnly day, string deviceId)
    {
        var date = day.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var files = new SortedDictionary<int, string>();

        foreach (var path in Directory.EnumerateFiles(deviceDirectory, "*_events.csv"))
        {
            var match = HourFileName().Match(Path.GetFileName(path));
            if (!match.Success || match.Groups[1].Value != date
                || !match.Groups[2].Value.Equals(deviceId, StringComparison.OrdinalIgnoreCase))
                continue;

            var hour = int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
            if (hour is >= 0 and <= 23)
                files[hour] = path;
        }

        return files;
    }

    private static string? FindDevice(string datePath, string deviceId) =>
        Directory.EnumerateDirectories(datePath)
            .FirstOrDefault(d => Path.GetFileName(d).Equals(deviceId, StringComparison.OrdinalIgnoreCase));

    [GeneratedRegex(@"^(\d{8})_(.+)_h(\d{2})_events\.csv$")]
    private static partial Regex HourFileName();
}
