namespace AutoTrainer.Api.Jobs;

internal static class JobScheduleFile
{
    // 49 days, under the ~49.7-day ceiling on a CancellationTokenSource delay.
    internal const int MaxRunSecondsLimit = 49 * 24 * 60 * 60;

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false,
    };

    public static IReadOnlyDictionary<string, JobSchedule> Parse(string json, DateTime nowUtc)
    {
        FileDto? file;

        try
        {
            file = JsonSerializer.Deserialize<FileDto>(json, Options);
        }
        catch (JsonException ex)
        {
            throw new JobScheduleException([$"The schedule file is invalid: {ex.Message}"]);
        }

        if (file is null)
            throw new JobScheduleException(["The schedule file is empty"]);

        var problems = new List<string>();
        var schedules = new Dictionary<string, JobSchedule>(StringComparer.Ordinal);

        foreach (var (name, entry) in file.Jobs)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                problems.Add("A job name in the schedule file is blank");
                continue;
            }

            if (entry is null)
            {
                problems.Add($"Job '{name}': the entry is null");
                continue;
            }

            // CronFormat.Standard doesn't stop macros, and @every_second would run the job every second. Splitting
            // on any whitespace matches Cronos, which accepts tabs between fields.
            if (entry.Cron.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length != 5)
            {
                problems.Add($"Job '{name}': '{entry.Cron}' must have exactly 5 fields (minute, hour, day of month, " +
                    "month, day of week); macros such as @daily are not accepted");
                continue;
            }

            CronExpression cron;

            try
            {
                cron = CronExpression.Parse(entry.Cron, CronFormat.Standard);
            }
            // MissingSeedException, thrown for the H syntax, is not a CronFormatException.
            catch (Exception ex) when (ex is CronFormatException or MissingSeedException)
            {
                problems.Add($"Job '{name}': '{entry.Cron}' is not a valid 5-field cron expression: {ex.Message}");
                continue;
            }

            if (cron.GetNextOccurrence(nowUtc) is null)
            {
                problems.Add($"Job '{name}': '{entry.Cron}' never occurs");
                continue;
            }

            if (entry.MaxRunSeconds is { } seconds && seconds is < 1 or > MaxRunSecondsLimit)
            {
                problems.Add($"Job '{name}': maxRunSeconds must be between 1 and {MaxRunSecondsLimit}");
                continue;
            }

            schedules.Add(name, new JobSchedule(entry.Cron, cron, entry.RunAtStartup,
                entry.MaxRunSeconds is { } s ? TimeSpan.FromSeconds(s) : null));
        }

        if (problems.Count > 0)
            throw new JobScheduleException(problems);

        return schedules;
    }

    private sealed class FileDto
    {
        public required Dictionary<string, EntryDto?> Jobs { get; init; }
    }

    private sealed class EntryDto
    {
        public required string Cron { get; init; }

        public required bool RunAtStartup { get; init; }

        public int? MaxRunSeconds { get; init; }
    }
}
