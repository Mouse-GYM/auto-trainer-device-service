using Microsoft.AspNetCore.Http.Features;

namespace AutoTrainer.Api.Auth;

// Admits tokenless requests that arrive on the loopback-only admin port, for the in-container load-events command.
//
// nginx in the container proxies every outside request to Kestrel from 127.0.0.1, so a loopback remote address
// alone proves nothing. Only a listener bound to loopback alone, which nginx never proxies to, can be trusted. The
// port is a constant rather than configuration so no setting can name nginx's target as trusted, and the exemption
// turns on only after the actual bindings are checked, so a misconfigured listener fails closed.
public sealed class LocalAdminAccess
{
    public const int Port = 8081;

    public bool Enabled { get; private set; }

    public void Configure(IEnumerable<string> boundAddresses)
    {
        var onPort = boundAddresses.Select(BindingAddress.Parse).Where(a => a.Port == Port).ToList();
        Enabled = onPort.Count > 0 && onPort.All(a => IsLoopbackHost(a.Host));
    }

    public bool IsLocal(HttpContext http) =>
        Enabled && http.Connection.LocalPort == Port
        && http.Connection.RemoteIpAddress is { } ip && IPAddress.IsLoopback(ip);

    // A wildcard (0.0.0.0, [::], *, +) or any other host is not loopback.
    private static bool IsLoopbackHost(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || (IPAddress.TryParse(host.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip));
}
