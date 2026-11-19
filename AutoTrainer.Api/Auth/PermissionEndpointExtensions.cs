namespace AutoTrainer.Api.Auth;

public static class PermissionEndpointExtensions
{
    // Any one of the listed permissions admits the caller. No valid token is a 401; a token without any of
    // them is a 403.
    public static TBuilder RequirePermission<TBuilder>(this TBuilder builder, params Permission[] anyOf)
        where TBuilder : IEndpointConventionBuilder =>
        builder.RequireAuthorization(policy => policy
            .RequireAuthenticatedUser()
            .RequireAssertion(context => anyOf.Any(p => context.User.HasPermission(p))));
}
