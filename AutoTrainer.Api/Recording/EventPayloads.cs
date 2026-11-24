using AutoTrainer.Api.ApiTypes;

namespace AutoTrainer.Api.Recording;

public sealed record PayloadFailure(Type PayloadType, JsonException Exception);

// The payload type is a function of the kind alone (an event carries no type tag), so it is resolved from
// ApiEventPayloadMap -- the mirror of the Python build_event map. Shared by the live path and the event-file
// loader so both produce the same payload object. Not under ApiTypes/, which the sync skill regenerates.
public static class EventPayloads
{
    // Null when the kind has no payload, the event carried none, or the payload is malformed; `failure` is set
    // only for the last.
    public static object? Deserialize(ApiEventKind kind, object? context, out PayloadFailure? failure)
    {
        failure = null;

        if (context is not JsonElement element || element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;

        var type = ApiEventPayloadMap.PayloadType(kind);

        if (type is null)
            return null;

        try
        {
            return element.Deserialize(type, JsonDefaults.CamelCase);
        }
        catch (JsonException ex)
        {
            failure = new PayloadFailure(type, ex);
            return null;
        }
    }
}
