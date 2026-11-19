using AutoTrainer.Api.Options;
using Xunit;

namespace AutoTrainer.Api.Tests.Options;

public class AwsOptionsTests
{
    private static AwsOptions Full() => new()
    {
        Region = "us-east-2",
        AccessKeyId = "key-id",
        AccessKey = "key",
        Sns = new SnsOptions { TopicArn = "arn:test" },
        Cognito = new CognitoOptions { UserPoolId = "us-east-2_Pool", ClientId = "client" }
    };

    [Fact]
    public void IsSnsConfigured_AllSet_IsTrue()
    {
        Assert.True(Full().IsSnsConfigured);
    }

    [Theory]
    [InlineData("region")]
    [InlineData("keyId")]
    [InlineData("key")]
    [InlineData("topic")]
    public void IsSnsConfigured_NeedsRegionCredentialsAndTopic(string blank)
    {
        var aws = Full();

        switch (blank)
        {
            case "region": aws.Region = ""; break;
            case "keyId": aws.AccessKeyId = ""; break;
            case "key": aws.AccessKey = " "; break;
            case "topic": aws.Sns.TopicArn = ""; break;
        }

        Assert.False(aws.IsSnsConfigured);
    }

    [Fact]
    public void IsCognitoConfigured_NeedsRegionPoolAndClient_ButNotCredentials()
    {
        var aws = Full();
        aws.AccessKeyId = "";
        aws.AccessKey = "";
        Assert.True(aws.IsCognitoConfigured);

        Assert.False(new AwsOptions { Region = "", Cognito = Full().Cognito }.IsCognitoConfigured);
        var noPool = new AwsOptions { Region = "us-east-2", Cognito = new CognitoOptions { ClientId = "c" } };
        var noClient = new AwsOptions { Region = "us-east-2", Cognito = new CognitoOptions { UserPoolId = "p" } };
        Assert.False(noPool.IsCognitoConfigured);
        Assert.False(noClient.IsCognitoConfigured);
    }

    [Fact]
    public void CognitoIssuer_IsBuiltFromRegionAndPool()
    {
        Assert.Equal("https://cognito-idp.us-east-2.amazonaws.com/us-east-2_Pool", Full().CognitoIssuer);
    }
}
