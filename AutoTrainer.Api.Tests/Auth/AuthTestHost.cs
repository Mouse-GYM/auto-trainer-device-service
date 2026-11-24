using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using AutoTrainer.Api.Auth;
using AutoTrainer.Api.CommandQueue;
using AutoTrainer.Api.Contracts;
using AutoTrainer.Api.Data;
using AutoTrainer.Api.Data.Stores;
using AutoTrainer.Api.Endpoints;
using AutoTrainer.Api.Hub;
using AutoTrainer.Api.Models;
using AutoTrainer.Api.Options;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Moq;

namespace AutoTrainer.Api.Tests.Auth;

// The production authentication and authorization setup and the real note routes, in process. Only the token
// signing key is swapped: nothing reaches Cognito, and the tests mint their own tokens.
internal sealed class AuthTestHost : IAsyncDisposable
{
    public const string Region = "us-east-2";
    public const string PoolId = "us-east-2_TestPool";
    public const string ClientId = "test-client";
    public const string Issuer = $"https://cognito-idp.{Region}.amazonaws.com/{PoolId}";

    private static readonly RsaSecurityKey SigningKey = new(RSA.Create(2048)) { KeyId = "test" };

    public static SecurityKey SigningKeyForTests => SigningKey;

    private readonly WebApplication _app;

    private AuthTestHost(WebApplication app, Mock<IDeviceDataStore> store)
    {
        _app = app;
        Store = store;
        Client = app.GetTestClient();
    }

    public HttpClient Client { get; }

    public Mock<IDeviceDataStore> Store { get; }

    public static async Task<AuthTestHost> StartAsync(bool cognitoConfigured = true)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();

        builder.Services.Configure<AwsOptions>(o =>
        {
            o.Region = Region;
            o.Cognito.UserPoolId = cognitoConfigured ? PoolId : "";
            o.Cognito.ClientId = ClientId;
        });

        builder.Services.AddCognitoAuthentication();

        // Runs after the JWT handler's own post-configure, so it replaces the metadata manager built from Authority.
        builder.Services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, o =>
        {
            o.ConfigurationManager = null;
            o.Authority = null;
            o.TokenValidationParameters.IssuerSigningKey = SigningKey;
        });

        var store = new Mock<IDeviceDataStore>();
        store.Setup(s => s.GetLatestSystemNoteAsync(It.IsAny<CancellationToken>())).ReturnsAsync((NoteDto?)null);
        store.Setup(s => s.GetAnimalNotesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AnimalNotes.Empty);
        store.Setup(s => s.GetSystemNotesAsync(It.IsAny<SortRequest>(), It.IsAny<PageRequest>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(PagedResult<NoteDto>.Empty(1, 50));

        // Every service a mapped handler binds must be registered, or minimal APIs infer it as a request body.
        builder.Services.AddSingleton(store.Object);
        builder.Services.AddSingleton(new Mock<IAnimalDataStore>().Object);
        builder.Services.AddSingleton(new Mock<ISqliteStorage>().Object);
        builder.Services.AddSingleton(BuildDevice(store.Object));

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapDeviceEndpoints();
        app.MapAnimalEndpoints();
        app.MapGet("/probe/any", () => "ok").RequirePermission(Permission.ManageAnyNote, Permission.EmergencyCommands);
        app.MapGet(MessageHub.Route + "/probe", (ClaimsPrincipal u) => u.CallerId()).RequireAuthorization();
        app.MapGet("/other/probe", (ClaimsPrincipal u) => u.CallerId()).RequireAuthorization();

        await app.StartAsync();
        return new AuthTestHost(app, store);
    }

    public static string Token(string sub = "sub-1", string[]? groups = null, string tokenUse = "access",
        string clientId = ClientId, string issuer = Issuer, DateTime? expires = null, SecurityKey? signingKey = null,
        bool withSubject = true)
    {
        var now = DateTime.UtcNow;
        var claims = new Dictionary<string, object> { ["token_use"] = tokenUse, ["client_id"] = clientId };

        if (withSubject)
            claims["sub"] = sub;

        if (groups is { Length: > 0 })
            claims["cognito:groups"] = groups;

        var expiresAt = expires ?? now.AddHours(1);

        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Claims = claims,
            IssuedAt = expiresAt.AddHours(-1),
            NotBefore = expiresAt.AddHours(-1),
            Expires = expiresAt,
            SigningCredentials = new SigningCredentials(signingKey ?? SigningKey, SecurityAlgorithms.RsaSha256)
        });
    }

    public static HttpRequestMessage Request(HttpMethod method, string uri, string? token = null, object? body = null)
    {
        var request = new HttpRequestMessage(method, uri);

        if (token is not null)
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);

        if (body is not null)
            request.Content = JsonContent.Create(body);

        return request;
    }

    private static AutotrainerDevice BuildDevice(IDeviceDataStore store)
    {
        var hub = new Mock<IHubContext<MessageHub, IMessageHub>>();
        var hubClients = new Mock<IHubClients<IMessageHub>>();
        hubClients.Setup(c => c.All).Returns(new Mock<IMessageHub>().Object);
        hub.Setup(h => h.Clients).Returns(hubClients.Object);

        return TestDevices.Create(new Mock<ICommandTaskQueue>().Object, hub.Object, store,
            new Mock<IAnimalDataStore>().Object);
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.DisposeAsync();
    }
}
