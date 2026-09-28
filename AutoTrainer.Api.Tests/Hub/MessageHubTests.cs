using System.Text.Json;
using AutoTrainer.Api.ApiTypes;
using AutoTrainer.Api.CommandQueue;
using AutoTrainer.Api.Contracts;
using AutoTrainer.Api.Hub;
using AutoTrainer.Api.Video;
using Microsoft.AspNetCore.SignalR;
using Moq;
using Xunit;

namespace AutoTrainer.Api.Tests.Hub;

// The hub's command ingress. Every command that takes a payload is unusable if Data does not survive this
// hop: the producer answers FAILED ("requires data") for an absent one.
public class MessageHubTests
{
    private static (MessageHub hub, Mock<ICommandTaskQueue> queue, List<ApiCommandRequest> queued) Build()
    {
        var queued = new List<ApiCommandRequest>();
        var queue = new Mock<ICommandTaskQueue>();
        queue.Setup(q => q.EnqueueAsync(It.IsAny<ApiCommandRequest>()))
            .Callback<ApiCommandRequest>(queued.Add)
            .Returns(ValueTask.CompletedTask);

        var clients = new Mock<IHubCallerClients<IMessageHub>>();
        clients.Setup(c => c.All).Returns(new Mock<IMessageHub>().Object);

        return (new MessageHub(new Mock<IWebRtcSessionManager>().Object) { Clients = clients.Object }, queue, queued);
    }

    // What a real client sends: SignalR's JSON protocol binds an object member to JsonElement, so the queued
    // request must carry that through to the producer unchanged.
    private static Dictionary<string, object> JsonPayload(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, object>>(json, JsonDefaults.CamelCase)!;

    [Fact]
    public async Task RequestCommand_ForwardsTheEnabledPayload()
    {
        var (hub, queue, queued) = Build();

        await hub.RequestCommand(new HubCommandRequest
        {
            Command = ApiCommandKind.SetAutoClampEnabled,
            Nonce = 7,
            Data = JsonPayload("""{"enabled":true}""")
        }, queue.Object);

        var request = Assert.Single(queued);
        Assert.Equal(ApiCommandKind.SetAutoClampEnabled, request.Command);
        Assert.Equal(7, request.Nonce);
        Assert.NotNull(request.Data);
        Assert.True(request.Data.ContainsKey("enabled"));

        // Asserted on the serialized form, because that is what actually reaches the producer.
        Assert.Contains("\"enabled\":true", JsonSerializer.Serialize(request, JsonDefaults.CamelCase));
    }

    [Fact]
    public async Task RequestCommand_ForwardsFalseRatherThanDroppingIt()
    {
        var (hub, queue, queued) = Build();

        await hub.RequestCommand(new HubCommandRequest
        {
            Command = ApiCommandKind.SetLiveAnalysisEnabled,
            Data = JsonPayload("""{"enabled":false}""")
        }, queue.Object);

        Assert.Contains("\"enabled\":false",
            JsonSerializer.Serialize(Assert.Single(queued), JsonDefaults.CamelCase));
    }

    // The mode setters take {mode: ...} rather than {enabled: bool}; nothing about the forwarding is
    // setting-specific, and this pins that.
    [Fact]
    public async Task RequestCommand_ForwardsAnyPayloadShape()
    {
        var (hub, queue, queued) = Build();

        await hub.RequestCommand(new HubCommandRequest
        {
            Command = ApiCommandKind.SetApplicationMode,
            Data = JsonPayload("""{"mode":"RUNNING"}""")
        }, queue.Object);

        Assert.Contains("\"mode\":\"RUNNING\"",
            JsonSerializer.Serialize(Assert.Single(queued), JsonDefaults.CamelCase));
    }

    // A command with no payload still queues one; null Data is correct here, and only here.
    [Fact]
    public async Task RequestCommand_WithNoPayload_QueuesNullData()
    {
        var (hub, queue, queued) = Build();

        await hub.RequestCommand(new HubCommandRequest { Command = ApiCommandKind.GetStatus }, queue.Object);

        Assert.Null(Assert.Single(queued).Data);
    }

    [Fact]
    public async Task RequestCommand_EchoesTheRequestToClients()
    {
        var queued = new List<ApiCommandRequest>();
        var queue = new Mock<ICommandTaskQueue>();
        queue.Setup(q => q.EnqueueAsync(It.IsAny<ApiCommandRequest>()))
            .Callback<ApiCommandRequest>(queued.Add)
            .Returns(ValueTask.CompletedTask);

        var all = new Mock<IMessageHub>();
        var clients = new Mock<IHubCallerClients<IMessageHub>>();
        clients.Setup(c => c.All).Returns(all.Object);

        var hub = new MessageHub(new Mock<IWebRtcSessionManager>().Object) { Clients = clients.Object };
        var request = new HubCommandRequest
        {
            Command = ApiCommandKind.SetTunnelSweepEnabled,
            Data = JsonPayload("""{"enabled":true}""")
        };

        await hub.RequestCommand(request, queue.Object);

        all.Verify(c => c.CommandRequested(request), Times.Once);
    }

    private static (MessageHub hub, Mock<IWebRtcSessionManager> sessions) BuildLiveFeed(string connectionId)
    {
        var sessions = new Mock<IWebRtcSessionManager>();
        var context = new Mock<HubCallerContext>();
        context.Setup(c => c.ConnectionId).Returns(connectionId);

        return (new MessageHub(sessions.Object) { Context = context.Object }, sessions);
    }

    [Fact]
    public async Task StartLiveFeed_DelegatesToSessionManager_WithConnectionId()
    {
        var (hub, sessions) = BuildLiveFeed("conn-7");
        var answer = LiveFeedStartResult.Success(new LiveFeedAnswer("cage", "s1", "answer"));
        sessions.Setup(s => s.CreateSessionAsync("cage", "conn-7", "offer")).ReturnsAsync(answer);

        var result = await hub.StartLiveFeed(new LiveFeedOffer("cage", "offer"));

        Assert.Same(answer, result);
    }

    [Fact]
    public async Task StartLiveFeed_AtCapacity_ReturnsResultRatherThanThrowing()
    {
        var (hub, sessions) = BuildLiveFeed("conn-7");
        sessions.Setup(s => s.CreateSessionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync(LiveFeedStartResult.Failure(LiveFeedStartStatus.AtCapacity, "full"));

        var result = await hub.StartLiveFeed(new LiveFeedOffer("cage", "offer"));

        Assert.Equal(LiveFeedStartStatus.AtCapacity, result.Status);
        Assert.Null(result.Answer);
    }

    [Fact]
    public async Task AddLiveFeedIceCandidate_DelegatesToSessionManager()
    {
        var (hub, sessions) = BuildLiveFeed("conn-7");
        var candidate = new LiveFeedIceCandidate("s1", "candidate:1 1 udp 1 10.0.0.2 5000 typ host", "0", 0);

        await hub.AddLiveFeedIceCandidate(candidate);

        sessions.Verify(s => s.AddIceCandidate("s1", candidate), Times.Once);
    }

    [Fact]
    public async Task StopLiveFeed_ClosesThatSession()
    {
        var (hub, sessions) = BuildLiveFeed("conn-7");

        await hub.StopLiveFeed("s1");

        sessions.Verify(s => s.CloseSession("s1"), Times.Once);
    }

    [Fact]
    public async Task OnDisconnectedAsync_ClosesSessionsForConnection()
    {
        var (hub, sessions) = BuildLiveFeed("conn-7");

        await hub.OnDisconnectedAsync(null);

        sessions.Verify(s => s.CloseSessionsFor("conn-7"), Times.Once);
    }
}
