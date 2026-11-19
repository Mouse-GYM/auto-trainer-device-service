using AutoTrainer.Api.Auth;

namespace AutoTrainer.Api.Endpoints;

internal static class LoggableQuery
{
    // SignalR clients send their access token in the query string; no log line may carry it.
    public static string From(HttpRequest request)
    {
        if (!request.Query.ContainsKey(CognitoAuthentication.QueryTokenParameter))
            return request.QueryString.ToString();

        return QueryString.Create(request.Query.Where(p => !string.Equals(
            p.Key, CognitoAuthentication.QueryTokenParameter, StringComparison.OrdinalIgnoreCase))).ToString();
    }
}
