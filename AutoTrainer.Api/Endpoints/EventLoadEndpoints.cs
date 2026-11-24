using AutoTrainer.Api.Auth;
using AutoTrainer.Api.EventFiles;
using Microsoft.AspNetCore.Http.HttpResults;

namespace AutoTrainer.Api.Endpoints;

public sealed record EventLoadDayDto(DateOnly Day);

public static class EventLoadEndpoints
{
    public static IEndpointRouteBuilder MapEventLoadEndpoints(this IEndpointRouteBuilder app)
    {
        var loads = app.MapGroup("/device/eventloads").LogRequestsInDevelopment(app).LogClientDisconnects();

        // Not RequireAuthenticatedUser, which would turn the tokenless local caller away. Any other caller still
        // gets 401 with no valid token (the failed policy's challenge) and 403 without DeviceControl.
        loads.MapPost("", RunEventLoad).RequireAuthorization(policy => policy.RequireAssertion(ctx =>
            (ctx.Resource is HttpContext http
                && http.RequestServices.GetRequiredService<LocalAdminAccess>().IsLocal(http))
            || ctx.User.HasPermission(Permission.DeviceControl)));

        return app;
    }

    // A whole-day load can take minutes. The request's cancellation is the load's, so a disconnected client cancels
    // the load (saved as canceled).
    internal static async Task<Results<Ok<EventLoadResult>, UnprocessableEntity<string>>> RunEventLoad(
        EventLoadDayDto body, IEventFileLoader loader, CancellationToken ct)
    {
        try
        {
            return TypedResults.Ok(await loader.LoadAsync(new EventLoadRequest(body.Day, "endpoint"), ct));
        }
        catch (EventLoadException ex)
        {
            return TypedResults.UnprocessableEntity(ex.Message);
        }
    }
}
