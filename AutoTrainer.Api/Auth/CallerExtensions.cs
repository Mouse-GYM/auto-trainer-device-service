namespace AutoTrainer.Api.Auth;

public static class CallerExtensions
{
    public static bool HasPermission(this ClaimsPrincipal? user, Permission permission) =>
        user?.Identity?.IsAuthenticated == true
        && GroupPermissions.AnyGrants(user.FindAll(CognitoClaims.Groups).Select(c => c.Value), permission);

    // The caller's stable id within the pool; null for an anonymous caller.
    public static string? CallerId(this ClaimsPrincipal? user) =>
        user?.Identity?.IsAuthenticated == true ? user.FindFirst(CognitoClaims.Subject)?.Value : null;
}
