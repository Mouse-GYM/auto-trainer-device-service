using AutoTrainer.Api.Options;

namespace AutoTrainer.Api.Aws;

public interface IAwsClientFactory
{
    // Callers check AwsOptions.Is<Service>Configured first; asking without a region or credentials throws.
    IAmazonSimpleNotificationService GetSnsClient();
}

public sealed class AwsClientFactory : IAwsClientFactory, IDisposable
{
    private readonly AwsOptions _aws;

    private readonly Lazy<IAmazonSimpleNotificationService> _sns;

    public AwsClientFactory(IOptions<AwsOptions> options)
    {
        _aws = options.Value;
        _sns = new(() => new AmazonSimpleNotificationServiceClient(Credentials(), Region()));
    }

    public IAmazonSimpleNotificationService GetSnsClient() => _sns.Value;

    private AWSCredentials Credentials() => _aws.HasCredentials
        ? new BasicAWSCredentials(_aws.AccessKeyId, _aws.AccessKey)
        : throw new InvalidOperationException("AWS credentials are not configured.");

    private RegionEndpoint Region() => !string.IsNullOrWhiteSpace(_aws.Region)
        ? RegionEndpoint.GetBySystemName(_aws.Region)
        : throw new InvalidOperationException("The AWS region is not configured.");

    public void Dispose()
    {
        if (_sns.IsValueCreated)
            _sns.Value.Dispose();
    }
}
