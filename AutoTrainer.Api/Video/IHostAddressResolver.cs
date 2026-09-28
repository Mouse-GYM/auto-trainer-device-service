namespace AutoTrainer.Api.Video;

public interface IHostAddressResolver
{
    Task<IPAddress[]> ResolveAsync(string hostName, CancellationToken cancellationToken);
}

public class DnsHostAddressResolver : IHostAddressResolver
{
    public Task<IPAddress[]> ResolveAsync(string hostName, CancellationToken cancellationToken) =>
        Dns.GetHostAddressesAsync(hostName, cancellationToken);
}
