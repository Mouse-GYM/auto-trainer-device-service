using AutoTrainer.Api.Contracts;
using AutoTrainer.Api.Hub;

namespace AutoTrainer.Api.Video;

// The only component that pushes LiveFeedStatus. StatusChanged is a synchronous event raised under the
// pipeline's state lock, so its handler must do no I/O: it only enqueues. A single reader then awaits each
// broadcast in turn, which keeps pushes in transition order and lets a failed push be caught without ending
// the loop — neither of which a discarded Task or an async void handler would give.
public partial class LiveFeedStatusWorker(
    LiveFeedRegistry registry,
    IHubContext<MessageHub, IMessageHub> hubContext,
    ILogger<LiveFeedStatusWorker> logger) : BackgroundService
{
    private readonly ILogger<LiveFeedStatusWorker> _logger = logger;

    // Transitions are edge-triggered and rare, so unbounded is safe.
    private readonly Channel<LiveFeedStatusDto> _channel = Channel.CreateUnbounded<LiveFeedStatusDto>(
        new UnboundedChannelOptions { SingleReader = true });

    // Subscribed here rather than in ExecuteAsync: since .NET 10, BackgroundService starts ExecuteAsync on the
    // thread pool, so a transition raised just after startup could otherwise be missed. Anything raised before
    // the loop starts waits in the channel.
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var pipeline in registry.All)
        {
            pipeline.StatusChanged += OnStatusChanged;
        }

        return base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var status in _channel.Reader.ReadAllAsync(stoppingToken))
            {
                try
                {
                    await hubContext.Clients.All.LiveFeedStatus(status);
                }
                catch (Exception ex)
                {
                    LogStatusPushError(ex, status.FeedId);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown: ReadAllAsync observed the stopping token.
        }
        finally
        {
            foreach (var pipeline in registry.All)
            {
                pipeline.StatusChanged -= OnStatusChanged;
            }

            _channel.Writer.TryComplete();
        }

        LogExiting(DateTimeOffset.Now);
    }

    private void OnStatusChanged(LiveFeedStatusDto status) => _channel.Writer.TryWrite(status);

    [LoggerMessage(Level = LogLevel.Error, Message = "Error pushing live feed status for {feedId}")]
    private partial void LogStatusPushError(Exception ex, string feedId);

    [LoggerMessage(Level = LogLevel.Information, Message = "LiveFeedStatusWorker exiting at: {time}")]
    private partial void LogExiting(DateTimeOffset time);
}
