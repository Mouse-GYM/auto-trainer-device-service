using System.Text.Json;
using AutoTrainer.Api.ApiTypes;
using AutoTrainer.Api.Recording;
using Xunit;

namespace AutoTrainer.Api.Tests.Recording;

public class EventPayloadsTests
{
    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void NoContext_NullAndUndefined_GiveNull()
    {
        Assert.Null(EventPayloads.Deserialize(ApiEventKind.SessionStarted, null, out var f1));
        Assert.Null(EventPayloads.Deserialize(ApiEventKind.SessionStarted, Json("null"), out var f2));
        Assert.Null(EventPayloads.Deserialize(ApiEventKind.SessionStarted, default(JsonElement), out var f3));
        Assert.Null(f1);
        Assert.Null(f2);
        Assert.Null(f3);
    }

    [Fact]
    public void KindWithoutAPayloadType_GivesNull()
    {
        var kind = Enum.GetValues<ApiEventKind>().First(k => ApiEventPayloadMap.PayloadType(k) is null);

        Assert.Null(EventPayloads.Deserialize(kind, Json("{\"a\":1}"), out var failure));
        Assert.Null(failure);
    }

    [Fact]
    public void MalformedPayload_GivesNull_AndAFailureNamingTheType()
    {
        Assert.Null(EventPayloads.Deserialize(ApiEventKind.SessionStarted, Json("{\"sessionId\":5}"), out var failure));
        Assert.Equal(nameof(ApiSessionStartedPayload), failure!.PayloadType.Name);
    }

    [Fact]
    public void ValidPayload_GivesTheTypedPayload()
    {
        var payload = EventPayloads.Deserialize(ApiEventKind.SessionStarted,
            Json("{\"sessionId\":\"s1\",\"isAnalysisDeferred\":true}"), out var failure);

        var started = Assert.IsType<ApiSessionStartedPayload>(payload);
        Assert.Equal(("s1", true), (started.SessionId, started.IsAnalysisDeferred));
        Assert.Null(failure);
    }
}
