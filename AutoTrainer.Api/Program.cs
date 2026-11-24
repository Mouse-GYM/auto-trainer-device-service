using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using AutoTrainer.Api.Auth;
using AutoTrainer.Api.Aws;
using AutoTrainer.Api.CommandQueue;
using AutoTrainer.Api.Data;
using AutoTrainer.Api.Endpoints;
using AutoTrainer.Api.Data.Stores;
using AutoTrainer.Api.Emergency;
using AutoTrainer.Api.EventFiles;
using AutoTrainer.Api.Hub;
using AutoTrainer.Api.Jobs;
using AutoTrainer.Api.MessageQueue;
using AutoTrainer.Api.Models;
using AutoTrainer.Api.Options;
using AutoTrainer.Api.Recording;
using AutoTrainer.Api.Video;
using AutoTrainer.Api.Workers;

// Command mode: no host, worker, subscription or database -- it calls the running service's endpoint.
if (LoadEventsCommand.IsInvoked(args))
    return await LoadEventsCommand.RunAsync(args, Console.Out);

var builder = WebApplication.CreateBuilder(args);

builder.Configuration.AddEnvironmentVariables(prefix: "Autotrainer_");

builder.Services.AddSignalR();

builder.Services.AddSingleton<AutotrainerDevice>();
builder.Services.AddSingleton<ICommandTaskQueue, CommandTaskQueue>();
builder.Services.AddSingleton<IEmergencyQueue, EmergencyTaskQueue>();
builder.Services.AddSingleton<DataWatcherService>();
builder.Services.AddSingleton<IWebRtcPeerFactory, SipSorceryPeerFactory>();
builder.Services.AddSingleton<IHostAddressResolver, DnsHostAddressResolver>();
builder.Services.AddSingleton<LiveFeedRegistry>();
builder.Services.AddSingleton<IWebRtcSessionManager, WebRtcSessionManager>();

builder.Services.AddSingleton<ISqliteStorage, SqliteStorage>();
builder.Services.AddDbContextFactory<DeviceDbContext>((sp, options) =>
{
    var storage = sp.GetRequiredService<ISqliteStorage>();
    options.UseSqlite(storage.DeviceConnectionString);
});
builder.Services.AddSingleton<IAnimalDbContextFactory, AnimalDbContextFactory>();
builder.Services.AddSingleton<IDeviceDataStore, DeviceDataStore>();
builder.Services.AddSingleton<IAnimalDataStore, AnimalDataStore>();
builder.Services.AddSingleton<IEventRecorder, EventRecorder>();
builder.Services.AddSingleton<IEventFileLoader, EventFileLoader>();
builder.Services.AddSingleton<LocalAdminAccess>();
builder.Services.AddSingleton<IAwsClientFactory, AwsClientFactory>();
// AddAuthentication also registers this, but only as a side effect; the scheduled jobs depend on it directly.
builder.Services.AddSingleton(TimeProvider.System);

builder.Services.AddHostedService<MessageSubscriptionWorker>();
builder.Services.AddHostedService<CommandQueueWorker>();
builder.Services.AddHostedService<EmergencyWorker>();
builder.Services.AddHostedService<ServiceHeartbeatWorker>();
builder.Services.AddHostedService<DeviceUpdateWorker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<DataWatcherService>());
builder.Services.AddHostedService<LiveFeedStatusWorker>();
builder.Services.AddScheduledJobs();

// This is not secure for something other than an internal network, however that is the only deployment condition that we intend to support.
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(
        builder =>
        {
            builder
                .AllowAnyOrigin()
                .AllowAnyHeader()
                .AllowAnyMethod();
        });
});


builder.Services.AddCognitoAuthentication();

builder.Logging.AddSimpleConsole(options =>
{
    options.SingleLine = true;
});

builder.Services.Configure<AutoTrainerOptions>(builder.Configuration.GetSection(AutoTrainerOptions.AutoTrainer));
builder.Services.Configure<MessageQueueOptions>(builder.Configuration.GetSection(AutoTrainerOptions.AutoTrainer).GetSection(MessageQueueOptions.MessageQueue));
builder.Services.Configure<CommandQueueOptions>(builder.Configuration.GetSection(AutoTrainerOptions.AutoTrainer).GetSection(CommandQueueOptions.CommandQueue));
builder.Services.Configure<DataOptions>(builder.Configuration.GetSection(AutoTrainerOptions.AutoTrainer).GetSection(DataOptions.Data));
builder.Services.Configure<WebRtcOptions>(builder.Configuration.GetSection(AutoTrainerOptions.AutoTrainer).GetSection(WebRtcOptions.WebRtc));
builder.Services.Configure<AwsOptions>(builder.Configuration.GetSection(AutoTrainerOptions.AutoTrainer).GetSection(AwsOptions.Aws));

var app = builder.Build();

// SIPSorcery logs through a static factory of its own and captures loggers in static fields on first use, so
// this must run before any peer is created. Its level is Logging:LogLevel:SIPSorcery.
SIPSorcery.LogFactory.Set(app.Services.GetRequiredService<ILoggerFactory>());

var storage = app.Services.GetRequiredService<ISqliteStorage>();
var startupLogger = app.Services.GetRequiredService<ILogger<Program>>();

// The tokenless local admin port is trusted only once Kestrel's actual bindings show it is loopback-only. A request
// that arrives before then finds the exemption off and needs a token.
app.Lifetime.ApplicationStarted.Register(() =>
{
    var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses
        ?? [];
    var localAdmin = app.Services.GetRequiredService<LocalAdminAccess>();
    localAdmin.Configure(addresses);
    if (!localAdmin.Enabled)
        startupLogger.LogWarning(
            "The local admin port {Port} is not bound to loopback alone ({Addresses}); every load-events caller needs a token.",
            LocalAdminAccess.Port, string.Join(", ", addresses));
});

var jobProblems = ScheduledJobs.Validate(app.Services);

if (jobProblems.Count > 0)
{
    foreach (var problem in jobProblems)
    {
        startupLogger.ScheduledJobConfigurationInvalid(problem);
    }

    return 1;
}

if (!storage.EnsureDirectories(out var storageError))
{
    startupLogger.StorageDirectoriesInitFailed(storage.RootPath, storageError);
    return 1;
}

if (File.Exists(storage.DeviceDatabasePath))
{
    startupLogger.DeviceDatabaseFound(storage.DeviceDatabasePath);
}
else
{
    startupLogger.DeviceDatabaseNotFound(storage.DeviceDatabasePath);
}

try
{
    await app.Services.GetRequiredService<IDeviceDataStore>().InitializeAsync();
}
catch (Exception ex)
{
    startupLogger.DeviceDatabaseMigrationFailed(ex);
    return 1;
}

// Device-owned values come from the database, not from a message. Load them before app.Run() starts any
// hosted service, so the first SystemConfigurationChanged already carries them.
await app.Services.GetRequiredService<AutotrainerDevice>().InitializeAsync();

var aws = app.Services.GetRequiredService<IOptions<AwsOptions>>().Value;

if (!aws.IsCognitoConfigured)
    startupLogger.CognitoNotConfigured();
// Pool ids are "<region>_<id>". A mismatch derives the wrong issuer, so every token would fail validation.
else if (!aws.Cognito.UserPoolId.StartsWith(aws.Region + "_", StringComparison.Ordinal))
    startupLogger.CognitoPoolRegionMismatch(aws.Cognito.UserPoolId, aws.Region);

app.Use(async (context, next) =>
{
    if (context.Request.Headers.ContainsKey("Access-Control-Request-Private-Network"))
    {
        context.Response.Headers["Access-Control-Allow-Private-Network"] = "true";
    }

    await next();
});

app.UseCors();
app.UseAuthentication();
app.UseAuthorization();

app.MapDeviceEndpoints();
app.MapReachEndpoints();
app.MapIntertrialResultEndpoints();
app.MapSessionEndpoints();
app.MapAnimalEndpoints();
app.MapLiveFeedEndpoints();
app.MapReportEndpoints();
app.MapEventLoadEndpoints();

app.MapHub<MessageHub>(MessageHub.Route, options => options.CloseOnAuthenticationExpiration = true);

app.MapGet("/health", () => Results.Ok());

app.Run();

return 0;

internal static partial class ProgramLog
{
    [LoggerMessage(Level = LogLevel.Error, Message = "Unable to initialize SQLite storage directories at {root}: {error}")]
    public static partial void StorageDirectoriesInitFailed(this ILogger logger, string root, string? error);

    [LoggerMessage(Level = LogLevel.Information, Message = "Device database found at {path}")]
    public static partial void DeviceDatabaseFound(this ILogger logger, string path);

    [LoggerMessage(Level = LogLevel.Information, Message = "Device database not found at {path}; it will be created")]
    public static partial void DeviceDatabaseNotFound(this ILogger logger, string path);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to create/migrate the device database")]
    public static partial void DeviceDatabaseMigrationFailed(this ILogger logger, Exception ex);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cognito is not configured (AWS region, user pool id and app client id are all required); every request that needs a sign-in will be rejected")]
    public static partial void CognitoNotConfigured(this ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cognito user pool {poolId} is not in the configured AWS region {region}; every sign-in token will be rejected")]
    public static partial void CognitoPoolRegionMismatch(this ILogger logger, string poolId, string region);

    [LoggerMessage(Level = LogLevel.Error, Message = "Invalid scheduled job configuration: {problem}")]
    public static partial void ScheduledJobConfigurationInvalid(this ILogger logger, string problem);
}
