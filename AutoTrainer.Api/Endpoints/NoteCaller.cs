using AutoTrainer.Api.Auth;
using AutoTrainer.Api.Data.Stores;

namespace AutoTrainer.Api.Endpoints;

internal static class NoteCaller
{
    // Null only for an anonymous caller, which the routes' RequirePermission already turns away.
    public static NoteActor? From(ClaimsPrincipal user) =>
        user.CallerId() is { } id ? new NoteActor(id, user.HasPermission(Permission.ManageAnyNote)) : null;
}
