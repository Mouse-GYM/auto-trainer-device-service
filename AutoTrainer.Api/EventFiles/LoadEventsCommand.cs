using AutoTrainer.Api.ApiTypes;
using AutoTrainer.Api.Auth;
using AutoTrainer.Api.Endpoints;

namespace AutoTrainer.Api.EventFiles;

// `dotnet AutoTrainer.Api.dll load-events [day]`, run inside the container. It starts no host, worker or
// subscription and opens no database: it posts to the running service's local admin port, which needs no token,
// so every load runs inside the service process.
public static class LoadEventsCommand
{
    public const string Verb = "load-events";

    private const int SectionLimit = 50;

    private const string Usage = "Usage: dotnet AutoTrainer.Api.dll load-events [yyyy-MM-dd | yyyyMMdd]\n" +
        "  Loads one completed device-local day (default: yesterday) through the running service.";

    public static bool IsInvoked(string[] args) => args.Length > 0 && args[0] == Verb;

    // `args` excludes the verb. The day is not checked against today here: the loader refuses it for every caller,
    // and the command prints that refusal.
    internal static bool TryParse(IReadOnlyList<string> args, DateOnly today, out DateOnly day, out string? error)
    {
        day = today.AddDays(-1);
        error = null;

        if (args.Count == 0)
            return true;

        if (args.Count > 1)
        {
            error = $"Expected at most one day, got {args.Count} arguments.";
            return false;
        }

        if (DateOnly.TryParseExact(args[0], ["yyyy-MM-dd", "yyyyMMdd"], CultureInfo.InvariantCulture,
                DateTimeStyles.None, out day))
            return true;

        error = $"'{args[0]}' is not a day (yyyy-MM-dd or yyyyMMdd).";
        return false;
    }

    public static async Task<int> RunAsync(string[] args, TextWriter output, HttpMessageHandler? handler = null)
    {
        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };
        Console.CancelKeyPress += onCancel;

        try
        {
            // The container's TZ is the producer's zone, so its local date is the device-local date.
            if (!TryParse(args.Skip(1).ToList(), DateOnly.FromDateTime(DateTime.Now), out var day, out var error))
            {
                await output.WriteLineAsync(error);
                await output.WriteLineAsync(Usage);
                return 1;
            }

            using var http = new HttpClient(handler ?? new HttpClientHandler()) { Timeout = Timeout.InfiniteTimeSpan };
            var url = $"http://127.0.0.1:{LocalAdminAccess.Port}/device/eventloads";

            HttpResponseMessage response;
            try
            {
                response = await http.PostAsJsonAsync(url, new EventLoadDayDto(day), JsonDefaults.CamelCase, cts.Token);
            }
            catch (HttpRequestException)
            {
                await output.WriteLineAsync($"The service is not running on 127.0.0.1:{LocalAdminAccess.Port}.");
                return 1;
            }

            using (response)
            {
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    var result = await response.Content.ReadFromJsonAsync<EventLoadResult>(JsonDefaults.CamelCase,
                        cts.Token);
                    if (result is null)
                    {
                        await output.WriteLineAsync("The service returned no load result.");
                        return 1;
                    }

                    await PrintAsync(result, output);
                    return 0;
                }

                var body = await response.Content.ReadAsStringAsync(cts.Token);
                if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
                {
                    await output.WriteLineAsync(Unquote(body));
                    return 1;
                }

                await output.WriteLineAsync($"The service answered {(int)response.StatusCode} {response.ReasonPhrase}.");
                if (!string.IsNullOrWhiteSpace(body))
                    await output.WriteLineAsync(body);
                return 1;
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // Aborting the request cancels the load in the service.
            await output.WriteLineAsync("Canceled.");
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }
    }

    // A 422 carries the loader's message as a JSON string.
    private static string Unquote(string body)
    {
        try
        {
            return JsonSerializer.Deserialize<string>(body) ?? body;
        }
        catch (JsonException)
        {
            return body;
        }
    }

    internal static async Task PrintAsync(EventLoadResult result, TextWriter output)
    {
        await output.WriteLineAsync($"Day:            {result.Day:yyyy-MM-dd}");
        await output.WriteLineAsync($"Device:         {result.DeviceId} ({result.DeviceDirectory})");
        await output.WriteLineAsync($"Files read:     {result.FilesRead.Count}");
        foreach (var file in result.FilesRead)
            await output.WriteLineAsync($"  {file}");
        await output.WriteLineAsync(
            $"Missing hours:  {(result.MissingHours.Count == 0 ? "none" : string.Join(", ", result.MissingHours))}");
        await output.WriteLineAsync($"Zone verified:  {(result.TimeZoneVerified ? "yes" : "no (no dayStarted read)")}");
        await output.WriteLineAsync();

        var rows = result.Kinds
            .Where(k => k.Value.Recorded + k.Value.Skipped + k.Value.Failed + k.Value.Conflicts > 0)
            .OrderBy(k => k.Key.ToString(), StringComparer.Ordinal)
            .ToList();
        var width = Math.Max(4, rows.Count == 0 ? 0 : rows.Max(r => r.Key.ToString().Length));

        await output.WriteLineAsync(
            $"{"Kind".PadRight(width)}  {"Recorded",8}  {"Skipped",8}  {"Failed",8}  {"Conflicts",9}");
        foreach (var (kind, c) in rows)
            await output.WriteLineAsync(
                $"{kind.ToString().PadRight(width)}  {c.Recorded,8}  {c.Skipped,8}  {c.Failed,8}  {c.Conflicts,9}");

        await output.WriteLineAsync();
        await output.WriteLineAsync($"Unreadable rows: {result.UnreadableRows}");

        await SectionAsync(output, "Unclosed sessions", result.UnclosedSessions, s => s);
        await SectionAsync(output, "Conflicts", result.Conflicts,
            c => $"{c.File}:{c.Line} {c.EventKind} ({c.Identity.OccurredAt:O}, {c.Identity.EventIndex}) {c.Detail}");
        await SectionAsync(output, "Problems", result.Problems,
            p => $"{p.File}:{p.Line} {(p.EventKind is { } k ? k.ToString() : p.Kind.ToString())} {p.Message}");
    }

    private static async Task SectionAsync<T>(TextWriter output, string title, IReadOnlyList<T> items,
        Func<T, string> format)
    {
        if (items.Count == 0)
            return;

        await output.WriteLineAsync();
        await output.WriteLineAsync($"{title} ({items.Count}):");
        foreach (var item in items.Take(SectionLimit))
            await output.WriteLineAsync($"  {format(item)}");
        if (items.Count > SectionLimit)
            await output.WriteLineAsync($"  … and {items.Count - SectionLimit} more");
    }
}
