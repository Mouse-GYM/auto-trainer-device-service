using System.Net;
using System.Security.Cryptography;
using AutoTrainer.Api.Contracts;
using AutoTrainer.Api.Data.Stores;
using Microsoft.IdentityModel.Tokens;
using Moq;
using Xunit;

namespace AutoTrainer.Api.Tests.Auth;

// Through the real middleware and routes: what a browser actually gets back.
public class CognitoAuthenticationTests
{
    private static readonly string[] Viewer = ["Viewer"];
    private static readonly string[] Technician = ["Technician"];
    private static readonly string[] Admin = ["Admin"];

    private static NoteDto Note(int id) => new(id, "bench 3", "sub-1", null, DateTime.UtcNow, DateTime.UtcNow);

    private static async Task<HttpStatusCode> PostSystemNoteAsync(AuthTestHost host, string? token)
    {
        using var response = await host.Client.SendAsync(
            AuthTestHost.Request(HttpMethod.Post, "/device/systemnotes", token, new { body = "bench 3" }));
        return response.StatusCode;
    }

    [Fact]
    public async Task CreateSystemNote_NoToken_Returns401_AndDoesNotWrite()
    {
        await using var host = await AuthTestHost.StartAsync();

        Assert.Equal(HttpStatusCode.Unauthorized, await PostSystemNoteAsync(host, null));
        host.Store.Verify(s => s.AddSystemNoteAsync(It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CreateSystemNote_ViewerToken_Returns403()
    {
        await using var host = await AuthTestHost.StartAsync();

        Assert.Equal(HttpStatusCode.Forbidden, await PostSystemNoteAsync(host, AuthTestHost.Token(groups: Viewer)));
    }

    [Fact]
    public async Task CreateSystemNote_TechnicianToken_Returns201_WithTheSubAsAuthor()
    {
        await using var host = await AuthTestHost.StartAsync();
        host.Store.Setup(s => s.AddSystemNoteAsync("bench 3", "sub-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Note(1));

        Assert.Equal(HttpStatusCode.Created, await PostSystemNoteAsync(host, AuthTestHost.Token(groups: Technician)));
        host.Store.Verify(s => s.AddSystemNoteAsync("bench 3", "sub-1", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CreateSystemNote_IdToken_Returns401()
    {
        await using var host = await AuthTestHost.StartAsync();

        Assert.Equal(HttpStatusCode.Unauthorized,
            await PostSystemNoteAsync(host, AuthTestHost.Token(groups: Technician, tokenUse: "id")));
    }

    [Fact]
    public async Task CreateSystemNote_OtherClientId_Returns401()
    {
        await using var host = await AuthTestHost.StartAsync();

        Assert.Equal(HttpStatusCode.Unauthorized,
            await PostSystemNoteAsync(host, AuthTestHost.Token(groups: Technician, clientId: "another-client")));
    }

    [Fact]
    public async Task CreateSystemNote_WrongIssuer_Returns401()
    {
        await using var host = await AuthTestHost.StartAsync();
        var token = AuthTestHost.Token(groups: Technician,
            issuer: "https://cognito-idp.us-east-2.amazonaws.com/us-east-2_OtherPool");

        Assert.Equal(HttpStatusCode.Unauthorized, await PostSystemNoteAsync(host, token));
    }

    // Ten minutes is beyond the handler's default five-minute clock skew.
    [Fact]
    public async Task CreateSystemNote_ExpiredToken_Returns401()
    {
        await using var host = await AuthTestHost.StartAsync();
        var token = AuthTestHost.Token(groups: Technician, expires: DateTime.UtcNow.AddMinutes(-10));

        Assert.Equal(HttpStatusCode.Unauthorized, await PostSystemNoteAsync(host, token));
    }

    [Fact]
    public async Task CreateSystemNote_SignedByAnotherKey_Returns401()
    {
        await using var host = await AuthTestHost.StartAsync();
        var token = AuthTestHost.Token(groups: Technician,
            signingKey: new RsaSecurityKey(RSA.Create(2048)) { KeyId = "test" });

        Assert.Equal(HttpStatusCode.Unauthorized, await PostSystemNoteAsync(host, token));
    }

    [Fact]
    public async Task CreateSystemNote_NoSubject_Returns401()
    {
        await using var host = await AuthTestHost.StartAsync();

        Assert.Equal(HttpStatusCode.Unauthorized,
            await PostSystemNoteAsync(host, AuthTestHost.Token(groups: Technician, withSubject: false)));
    }

    [Fact]
    public async Task EditSystemNote_StoreSaysNotAuthor_Returns403()
    {
        await using var host = await AuthTestHost.StartAsync();
        host.Store.Setup(s => s.EditSystemNoteAsync(7, "x", It.IsAny<NoteActor>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWriteResult(NoteWriteOutcome.NotAuthor, null));

        using var response = await host.Client.SendAsync(AuthTestHost.Request(HttpMethod.Patch, "/device/systemnotes/7",
            AuthTestHost.Token(groups: Technician), new { body = "x" }));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task DeleteBehaviorNote_AdminToken_PassesManageAnyNoteToTheStore()
    {
        await using var host = await AuthTestHost.StartAsync();
        host.Store.Setup(s => s.DeleteBehaviorNoteAsync("mouse-1", 3, It.IsAny<NoteActor>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NoteWriteResult(NoteWriteOutcome.Ok, null));

        using var response = await host.Client.SendAsync(AuthTestHost.Request(HttpMethod.Delete,
            "/animals/mouse-1/behaviornotes/3", AuthTestHost.Token(groups: Admin)));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        host.Store.Verify(s => s.DeleteBehaviorNoteAsync("mouse-1", 3, new NoteActor("sub-1", true),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GetSystemNotes_NoToken_Returns200()
    {
        await using var host = await AuthTestHost.StartAsync();

        using var response = await host.Client.SendAsync(AuthTestHost.Request(HttpMethod.Get, "/device/systemnotes"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task GetSystemNotes_InvalidToken_StillReturns200()
    {
        await using var host = await AuthTestHost.StartAsync();

        using var response = await host.Client.SendAsync(
            AuthTestHost.Request(HttpMethod.Get, "/device/systemnotes", "not-a-token"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task RequirePermission_AnyListedPermission_Admits()
    {
        await using var host = await AuthTestHost.StartAsync();

        using var technician = await host.Client.SendAsync(
            AuthTestHost.Request(HttpMethod.Get, "/probe/any", AuthTestHost.Token(groups: Technician)));
        using var viewer = await host.Client.SendAsync(
            AuthTestHost.Request(HttpMethod.Get, "/probe/any", AuthTestHost.Token(groups: Viewer)));

        Assert.Equal(HttpStatusCode.OK, technician.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, viewer.StatusCode);
    }

    [Fact]
    public async Task HubPath_QueryToken_Authenticates()
    {
        await using var host = await AuthTestHost.StartAsync();

        using var response = await host.Client.GetAsync($"/messages/probe?access_token={AuthTestHost.Token()}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("sub-1", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task OtherPath_QueryToken_IsIgnored()
    {
        await using var host = await AuthTestHost.StartAsync();

        using var response = await host.Client.GetAsync($"/other/probe?access_token={AuthTestHost.Token()}");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task CognitoUnconfigured_ValidToken_Returns401_AndReadsStillWork()
    {
        await using var host = await AuthTestHost.StartAsync(cognitoConfigured: false);

        Assert.Equal(HttpStatusCode.Unauthorized,
            await PostSystemNoteAsync(host, AuthTestHost.Token(groups: Technician)));

        using var read = await host.Client.SendAsync(AuthTestHost.Request(HttpMethod.Get, "/device/systemnotes"));
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
    }
}
