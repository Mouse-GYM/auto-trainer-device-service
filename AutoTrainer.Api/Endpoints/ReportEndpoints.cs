using AutoTrainer.Api.Analysis;
using AutoTrainer.Api.Contracts;
using AutoTrainer.Api.Data;
using AutoTrainer.Api.Data.Stores;
using AutoTrainer.Api.Models;

namespace AutoTrainer.Api.Endpoints;

public static class ReportEndpoints
{
    internal const string AllAnimals = "all";

    public static IEndpointRouteBuilder MapReportEndpoints(this IEndpointRouteBuilder app)
    {
        var reports = app.MapGroup("/reports").LogRequestsInDevelopment(app).LogClientDisconnects();

        reports.MapGet("/head-fixation", GetHeadFixationReport);

        return app;
    }

    // start/end are inclusive local dates (end defaults to start, start to the device's day). animal is omitted (the
    // selected animal), an identifier, or "all".
    internal static async Task<IResult> GetHeadFixationReport(DateOnly? start, DateOnly? end, string? animal,
        AutotrainerDevice device, IAnimalDataStore animalStore, IDeviceDataStore deviceStore, ISqliteStorage storage,
        TimeProvider time, CancellationToken ct)
    {
        var zone = time.LocalTimeZone;
        var first = start ?? device.CurrentDeviceDay ?? DateOnly.FromDateTime(time.GetLocalNow().DateTime);

        if (!LocalDateRange.TryCreate(first, end ?? first, out var range))
            return TypedResults.BadRequest(
                $"Dates must be between {LocalDateRange.MinDate:yyyy-MM-dd} and {LocalDateRange.MaxDate:yyyy-MM-dd}.");

        // Checked before AnimalResolution so the token is reserved on this endpoint only. Real identifiers are
        // producer-generated UUIDs, so none can equal it.
        var all = string.Equals(animal, AllAnimals, StringComparison.OrdinalIgnoreCase);

        string? single = null;
        if (!all)
        {
            var res = AnimalResolution.Resolve(animal, device.Animal?.Identifier, storage);
            if (res.Error is { } error) return error;
            if (res.Empty) return TypedResults.Ok(HeadFixationAnalysis.Build(range, [], false, zone));
            single = res.Identifier!;
        }

        var registry = await deviceStore.GetAnimalsAsync(ct);

        List<(string Identifier, string? Name)> targets = all
            ? [.. registry.Select(a => (a.Identifier, NameOf(a)))]
            : [(single!, NameOf(registry.FirstOrDefault(a => a.Identifier == single)))];

        var fromUtc = range.FromUtc(zone);
        var toUtc = range.ToUtc(zone);

        var sources = new List<AnimalHeadFixationSource>(targets.Count);
        foreach (var (identifier, name) in targets)
        {
            var source = await animalStore.GetHeadFixationSourceAsync(identifier, fromUtc, toUtc, ct);
            sources.Add(new AnimalHeadFixationSource(identifier, name, source));
        }

        return TypedResults.Ok(HeadFixationAnalysis.Build(range, sources, perAnimalSummaries: all, zone));
    }

    private static string? NameOf(AnimalDto? animal) =>
        string.IsNullOrWhiteSpace(animal?.Name) ? null : animal.Name;
}
