using System.Net;
using System.Text.Json;
using AutoTrainer.Api.Data;
using AutoTrainer.Api.Data.Stores;
using AutoTrainer.Api.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace AutoTrainer.Api.Tests.Endpoints;

// The handler tests call the method directly; only a real pipeline exercises DateOnly query binding and the JSON
// shape the frontend reads.
public class ReportEndpointsHttpTests : IAsyncLifetime
{
    private readonly ReportTestRig _rig = new(ReportTestRig.UtcMinus7);
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();

        builder.Services.AddSingleton(_rig.Device);
        builder.Services.AddSingleton<IAnimalDataStore>(_rig.AnimalStore);
        builder.Services.AddSingleton<IDeviceDataStore>(_rig.DeviceStore);
        builder.Services.AddSingleton<ISqliteStorage>(_rig.Storage);
        builder.Services.AddSingleton<TimeProvider>(_rig.Time);

        _app = builder.Build();
        _app.MapReportEndpoints();
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    [Fact]
    public async Task Report_BindsDatesAndSerializesCamelCase()
    {
        var response = await _client.GetAsync("/reports/head-fixation?start=2026-11-04&animal=all");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = json.RootElement;
        Assert.Equal("2026-11-04", root.GetProperty("start").GetString());
        Assert.Equal("2026-11-04", root.GetProperty("end").GetString());
        Assert.Equal(JsonValueKind.Array, root.GetProperty("attempts").ValueKind);
        Assert.Equal(0, root.GetProperty("summary").GetProperty("attemptCount").GetInt32());
        Assert.Equal(1, root.GetProperty("days").GetArrayLength());
        Assert.Equal(JsonValueKind.Array, root.GetProperty("animals").ValueKind);
    }

    [Fact]
    public async Task UnparseableDate_Returns400()
    {
        var response = await _client.GetAsync("/reports/head-fixation?start=not-a-date");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        _rig.Dispose();
    }
}
