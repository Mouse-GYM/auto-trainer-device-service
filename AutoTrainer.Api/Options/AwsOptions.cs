namespace AutoTrainer.Api.Options;

public class AwsOptions
{
    public const string Aws = "Aws";

    // A region system name such as "us-east-2"; one region serves every AWS service the device uses.
    public string Region { get; set; } = "";

    public string AccessKeyId { get; set; } = "";

    // The secret access key paired with AccessKeyId.
    public string AccessKey { get; set; } = "";

    public SnsOptions Sns { get; set; } = new();

    public CognitoOptions Cognito { get; set; } = new();

    public bool HasCredentials =>
        !string.IsNullOrWhiteSpace(AccessKeyId) && !string.IsNullOrWhiteSpace(AccessKey);

    public bool IsSnsConfigured =>
        !string.IsNullOrWhiteSpace(Region) && HasCredentials && !string.IsNullOrWhiteSpace(Sns.TopicArn);

    // Token validation reads the pool's public signing keys, so Cognito needs no credentials.
    public bool IsCognitoConfigured =>
        !string.IsNullOrWhiteSpace(Region)
        && !string.IsNullOrWhiteSpace(Cognito.UserPoolId)
        && !string.IsNullOrWhiteSpace(Cognito.ClientId);

    public string CognitoIssuer => $"https://cognito-idp.{Region}.amazonaws.com/{Cognito.UserPoolId}";
}

public class SnsOptions
{
    public string TopicArn { get; set; } = "";
}

public class CognitoOptions
{
    public string UserPoolId { get; set; } = "";

    // The management-dashboard app client; Cognito access tokens carry it as client_id.
    public string ClientId { get; set; } = "";
}
