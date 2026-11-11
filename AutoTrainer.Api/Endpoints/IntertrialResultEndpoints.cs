using AutoTrainer.Api.Contracts;
using AutoTrainer.Api.Data;
using AutoTrainer.Api.Data.Stores;
using AutoTrainer.Api.Models;

namespace AutoTrainer.Api.Endpoints;

public static class IntertrialResultEndpoints
{
    public static IEndpointRouteBuilder MapIntertrialResultEndpoints(this IEndpointRouteBuilder app)
    {
        // Same within/animal/paging as the reach endpoints, so a caller can pull the results behind the reach
        // rows it already has for a period.
        app.MapGet("/intertrial-results", GetIntertrialResults).LogRequestsInDevelopment(app).LogClientDisconnects();
        app.MapGet("/intertrial-results/count", GetIntertrialResultsCount).LogRequestsInDevelopment(app)
            .LogClientDisconnects();
        return app;
    }

    internal static async Task<IResult> GetIntertrialResults(string? within, string? animal, int? page,
        int? pageSize, AutotrainerDevice device, IAnimalDataStore store, ISqliteStorage storage,
        CancellationToken ct)
    {
        if (!TimeWindow.TryParse(within, out var window))
            return TypedResults.BadRequest($"Invalid time window '{within}'. {TimeWindow.Usage}");

        var pr = PageRequest.From(page, pageSize);

        var res = AnimalResolution.Resolve(animal, device.Animal?.Identifier, storage);
        if (res.Error is { } error) return error;
        if (res.Empty) return TypedResults.Ok(PagedResult<IntertrialResultRecordDto>.Empty(pr.Page, pr.PageSize));

        var result = await store.GetIntertrialResultsAsync(res.Identifier!, window.StartUtc(DateTime.UtcNow), pr, ct);
        return TypedResults.Ok(result);
    }

    internal static async Task<IResult> GetIntertrialResultsCount(string? within, string? animal,
        AutotrainerDevice device, IAnimalDataStore store, ISqliteStorage storage, CancellationToken ct)
    {
        if (!TimeWindow.TryParse(within, out var window))
            return TypedResults.BadRequest($"Invalid time window '{within}'. {TimeWindow.Usage}");

        var res = AnimalResolution.Resolve(animal, device.Animal?.Identifier, storage);
        if (res.Error is { } error) return error;
        if (res.Empty) return TypedResults.Ok(new CountDto(0));

        var count = await store.CountIntertrialResultsAsync(res.Identifier!, window.StartUtc(DateTime.UtcNow), ct);
        return TypedResults.Ok(new CountDto(count));
    }
}
