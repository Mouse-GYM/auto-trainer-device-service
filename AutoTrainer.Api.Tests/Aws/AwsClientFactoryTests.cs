using Amazon;
using AutoTrainer.Api.Aws;
using AutoTrainer.Api.Options;
using Xunit;

namespace AutoTrainer.Api.Tests.Aws;

public class AwsClientFactoryTests
{
    private static AwsClientFactory Build(string region = "eu-west-1", string keyId = "key-id", string key = "key") =>
        new(Microsoft.Extensions.Options.Options.Create(
            new AwsOptions { Region = region, AccessKeyId = keyId, AccessKey = key }));

    // Constructing a client makes no network call, so this needs no AWS access.
    [Fact]
    public void GetSnsClient_UsesTheConfiguredRegion()
    {
        using var factory = Build();

        Assert.Equal(RegionEndpoint.EUWest1, factory.GetSnsClient().Config.RegionEndpoint);
    }

    [Fact]
    public void GetSnsClient_ReturnsOneClientForTheProcess()
    {
        using var factory = Build();

        Assert.Same(factory.GetSnsClient(), factory.GetSnsClient());
    }

    [Fact]
    public void GetSnsClient_WithoutCredentials_Throws()
    {
        using var factory = Build(keyId: "", key: "");

        Assert.Throws<InvalidOperationException>(() => factory.GetSnsClient());
    }

    [Fact]
    public void GetSnsClient_WithoutRegion_Throws()
    {
        using var factory = Build(region: "");

        Assert.Throws<InvalidOperationException>(() => factory.GetSnsClient());
    }
}
