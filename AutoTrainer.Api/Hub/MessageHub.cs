using AutoTrainer.Api.Auth;
using AutoTrainer.Api.CommandQueue;
using AutoTrainer.Api.Contracts;
using AutoTrainer.Api.Models;
using AutoTrainer.Api.ApiTypes;
using AutoTrainer.Api.Video;

namespace AutoTrainer.Api.Hub;

public class HubCommandRequest
{
    public ApiCommandKind Command { get; set; } = ApiCommandKind.None;

    public int CustomCommand { get; set; } = -1;

    public int Nonce { get; set; } = -1;

    // The command's request payload, passed through to the producer verbatim. Typed as a map rather than
    // object so it binds straight to ApiCommandRequest.Data: every command that takes one takes an object
    // ({enabled: bool} for the 1000-1099 settings, {mode: ...} for the mode setters), and a payload that is
    // not an object is a malformed request rather than something to forward.
    public Dictionary<string, object>? Data { get; set; } = null;
}

public interface IMessageHub
{
    Task Heartbeat(ApiHeartBeat heartbeat);

    Task ServiceHeartbeat(ApiHeartBeat heartbeat);

    Task EventReceived(ApiEvent apiEvent);

    Task RequestCommand(HubCommandRequest request);

    Task CommandRequested(HubCommandRequest request);

    Task CommandResponseReceived(object response);

    Task AlarmChanged(Alarm alarm);

    Task AlarmsChanged(List<Alarm> alarms);

    Task DetectorChanged(Detector detector);

    Task DetectorsChanged(List<Detector> detectors);

    Task ApplicationModeChanged(ApiApplicationMode mode);

    Task TrainingModeChanged(ApiTrainingMode mode);

    Task SystemStateChanged(SystemState state);

    Task PelletDeviceChanged(PelletDevice pelletDevice);

    Task TunnelDeviceChanged(TunnelDevice tunnelDevice);

    // Qualified because the bare name resolves to the AutoTrainer.Api.Analysis namespace from here.
    Task AnalysisChanged(Models.Analysis analysis);

    Task BehaviorChanged(Behavior behavior);

    // One trial's whole intertrial analysis, straight off the intertrialResponse event -- the reaches plus the
    // hand and other event lists and the trial's analysis scalars.
    Task IntertrialResultChanged(IntertrialResultDto result);

    Task AnimalChanged(Animal? animal);

    Task SessionEnded(SessionEnded session);

    Task SystemConfigurationChanged(SystemConfiguration config);

    // Identity only: which log, which animal, which note, what happened. Fires for every note mutation,
    // including one to an animal that is not selected -- which no live-model broadcast can reach.
    Task NoteChanged(NoteChangeDto change);

    Task DeviceDataPath(string? path);

    Task TrialPath(string? path);

    Task WebImagesPath(string? path);

    Task LatestWebImage(string? path);

    // Edge-triggered liveness of a live feed. Each push is the feed's current state, not a toggle.
    Task LiveFeedStatus(LiveFeedStatusDto status);
}

// OnDisconnectedAsync cannot take method-injected services, so the session manager comes in through the
// constructor.
public partial class MessageHub(IWebRtcSessionManager liveFeedSessions, ILogger<MessageHub> logger) : Hub<IMessageHub>
{
    public const string Route = "/messages";

    private readonly ILogger<MessageHub> _logger = logger;

    public async Task RequestCommand(HubCommandRequest request, ICommandTaskQueue queue)
    {
        if (CommandPermissions.Required(request.Command) is { } permission && !Context.User.HasPermission(permission))
        {
            var authenticated = Context.User?.Identity?.IsAuthenticated == true;
            LogCommandRejected(request.Command, Context.User.CallerId() ?? "anonymous", permission);
            throw new HubException(authenticated ? HubErrors.Forbidden : HubErrors.Unauthenticated);
        }

        // Data is forwarded, not dropped: the producer answers FAILED ("requires data") for any command whose
        // payload is absent, so a null here makes every setting and mode command unusable through this ingress.
        await queue.EnqueueAsync(
            new ApiCommandRequest(request.Command, request.CustomCommand, request.Nonce, request.Data));

        await Clients.All.CommandRequested(request);
    }

    // Per-caller request/response, unlike every other member here. The expected failures (disabled, unknown
    // feed, at capacity, bad offer) come back in the result rather than as a HubException.
    public Task<LiveFeedStartResult> StartLiveFeed(LiveFeedOffer offer) =>
        liveFeedSessions.CreateSessionAsync(offer.FeedId, Context.ConnectionId, offer.Sdp);

    public Task AddLiveFeedIceCandidate(LiveFeedIceCandidate candidate)
    {
        liveFeedSessions.AddIceCandidate(candidate.SessionId, candidate);
        return Task.CompletedTask;
    }

    public Task StopLiveFeed(string sessionId)
    {
        liveFeedSessions.CloseSession(sessionId);
        return Task.CompletedTask;
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        // A browser that closes the tab never sends StopLiveFeed; without this its port stays taken until the
        // peer connection's own state change fires, which can be tens of seconds.
        liveFeedSessions.CloseSessionsFor(Context.ConnectionId);
        return base.OnDisconnectedAsync(exception);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Rejected command {command} from {caller}: needs {permission}")]
    private partial void LogCommandRejected(ApiCommandKind command, string caller, Permission permission);
}
