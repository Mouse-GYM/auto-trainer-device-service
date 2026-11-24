using System.Globalization;
using AutoTrainer.Api.ApiTypes;
using System.Net;
using System.Net.Http.Json;
using AutoTrainer.Api.Auth;
using AutoTrainer.Api.EventFiles;
using AutoTrainer.Api.Options;
using AutoTrainer.Api.Tests.Auth;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Moq;
using System.Security.Cryptography;
using Xunit;
using AutoTrainer.Api.Endpoints;

namespace AutoTrainer.Api.Tests.Endpoints;

public sealed class EventLoadEndpointsTests : IAsyncDisposable
{
    private static readonly DateOnly Day = new(2026, 11, 11);

    private readonly Mock<IEventFileLoader> _loader = new();
    private WebApplication? _app;

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
            await _app.DisposeAsync();
    }

    private static EventLoadResult Result() => new(Day, "agx003", "/d", [], [], new Dictionary<AutoTrainer.Api.ApiTypes.ApiEventKind, EventKindCounts>(), 0, [], [], [], true);

    // The production authentication, a fake loader, and a middleware ahead of authentication that sets the
    // connection's local port and remote address from test headers.
    private async Task<HttpClient> StartAsync(bool configureLocal = true)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.Configure<AwsOptions>(o =>
        {
            o.Region = AuthTestHost.Region;
            o.Cognito.UserPoolId = AuthTestHost.PoolId;
            o.Cognito.ClientId = AuthTestHost.ClientId;
        });
        builder.Services.AddCognitoAuthentication();
        builder.Services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, o =>
        {
            o.ConfigurationManager = null;
            o.Authority = null;
            o.TokenValidationParameters.IssuerSigningKey = AuthTestHost.SigningKeyForTests;
        });

        var local = new LocalAdminAccess();
        if (configureLocal)
            local.Configure(["http://0.0.0.0:8080", "http://127.0.0.1:8081"]);
        builder.Services.AddSingleton(local);
        builder.Services.AddSingleton(_loader.Object);

        _app = builder.Build();
        _app.Use(async (context, next) =>
        {
            context.Connection.LocalPort = int.Parse(context.Request.Headers["X-Test-Port"].FirstOrDefault() ?? "8080");
            context.Connection.RemoteIpAddress =
                IPAddress.Parse(context.Request.Headers["X-Test-Remote"].FirstOrDefault() ?? "127.0.0.1");
            await next();
        });
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.MapEventLoadEndpoints();
        await _app.StartAsync();
        return _app.GetTestClient();
    }

    private static HttpRequestMessage Post(int port, string? token = null)
    {
        var request = AuthTestHost.Request(HttpMethod.Post, "/device/eventloads", token, new EventLoadDayDto(Day));
        request.Headers.Add("X-Test-Port", port.ToString(CultureInfo.InvariantCulture));
        return request;
    }

    [Fact]
    public async Task LocalPortFromLoopback_NeedsNoToken_AndCallsTheLoaderAsEndpoint()
    {
        _loader.Setup(l => l.LoadAsync(It.IsAny<EventLoadRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(Result());
        var client = await StartAsync();

        var response = await client.SendAsync(Post(8081));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("agx003", (await response.Content.ReadFromJsonAsync<EventLoadResult>(JsonDefaults.CamelCase))!.DeviceId);
        _loader.Verify(l => l.LoadAsync(new EventLoadRequest(Day, "endpoint"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task LocalPort_WithTheExemptionOff_NeedsAToken()
    {
        var client = await StartAsync(configureLocal: false);

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(Post(8081))).StatusCode);
    }

    [Fact]
    public async Task NginxPath_NeedsDeviceControl()
    {
        _loader.Setup(l => l.LoadAsync(It.IsAny<EventLoadRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(Result());
        var client = await StartAsync();

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(Post(8080))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await client.SendAsync(Post(8080, AuthTestHost.Token(groups: ["Technician"])))).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await client.SendAsync(Post(8080, AuthTestHost.Token(groups: ["Researcher"])))).StatusCode);
    }

    [Fact]
    public async Task EventLoadException_Is422WithItsMessage()
    {
        _loader.Setup(l => l.LoadAsync(It.IsAny<EventLoadRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new EventLoadException("2026-11-11 is the current or a future device day"));
        var client = await StartAsync();

        var response = await client.SendAsync(Post(8081));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Contains("current or a future", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task TheRequestsCancellation_ReachesTheLoader()
    {
        var seen = new TaskCompletionSource<CancellationToken>();
        _loader.Setup(l => l.LoadAsync(It.IsAny<EventLoadRequest>(), It.IsAny<CancellationToken>()))
            .Returns(async (EventLoadRequest _, CancellationToken ct) =>
            {
                seen.SetResult(ct);
                await Task.Delay(Timeout.Infinite, ct);
                return Result();
            });
        var client = await StartAsync();

        using var cts = new CancellationTokenSource();
        var send = client.SendAsync(Post(8081), cts.Token);
        var token = await seen.Task;
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send);
        Assert.True(SpinWait.SpinUntil(() => token.IsCancellationRequested, TimeSpan.FromSeconds(5)));
    }
}
