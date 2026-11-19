using AutoTrainer.Api.Hub;
using AutoTrainer.Api.Options;

namespace AutoTrainer.Api.Auth;

public static class CognitoAuthentication
{
    // SignalR's browser client sends the token here: a WebSocket upgrade cannot carry an Authorization header.
    public const string QueryTokenParameter = "access_token";

    public static IServiceCollection AddCognitoAuthentication(this IServiceCollection services)
    {
        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();
        services.AddAuthorization();

        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<IOptions<AwsOptions>>((options, awsOptions) =>
            {
                var aws = awsOptions.Value;

                // Without this, "sub" is renamed to the WS-* NameIdentifier URI on the way in.
                options.MapInboundClaims = false;
                // Cognito access tokens carry client_id rather than aud; OnTokenValidated checks it.
                options.TokenValidationParameters.ValidateAudience = false;
                options.TokenValidationParameters.ValidAlgorithms = [SecurityAlgorithms.RsaSha256];
                // A device without network access fails a first metadata fetch quickly instead of holding the
                // request for the default minute. Once fetched, keys are cached and refreshed in the background.
                options.BackchannelTimeout = TimeSpan.FromSeconds(10);

                if (aws.IsCognitoConfigured)
                {
                    options.Authority = aws.CognitoIssuer;
                    options.TokenValidationParameters.ValidIssuer = aws.CognitoIssuer;
                }

                options.Events = new JwtBearerEvents
                {
                    OnMessageReceived = context => OnMessageReceived(context, aws.IsCognitoConfigured),
                    OnTokenValidated = context => OnTokenValidated(context, aws.Cognito.ClientId),
                };
            });

        return services;
    }

    internal static Task OnMessageReceived(MessageReceivedContext context, bool cognitoConfigured)
    {
        if (!cognitoConfigured)
        {
            // Nothing can validate a token, so ignore it: every caller is anonymous and every mutation is rejected.
            context.NoResult();
            return Task.CompletedTask;
        }

        var queryToken = context.Request.Query[QueryTokenParameter].ToString();

        if (!string.IsNullOrEmpty(queryToken) && context.Request.Path.StartsWithSegments(MessageHub.Route))
            context.Token = queryToken;

        return Task.CompletedTask;
    }

    internal static Task OnTokenValidated(TokenValidatedContext context, string clientId)
    {
        var principal = context.Principal;

        if (principal?.FindFirst(CognitoClaims.TokenUse)?.Value != "access")
            context.Fail("Only Cognito access tokens are accepted.");
        else if (principal.FindFirst(CognitoClaims.ClientId)?.Value != clientId)
            context.Fail("The token was issued to a different app client.");
        else if (string.IsNullOrEmpty(principal.FindFirst(CognitoClaims.Subject)?.Value))
            context.Fail("The token has no subject.");

        return Task.CompletedTask;
    }
}
