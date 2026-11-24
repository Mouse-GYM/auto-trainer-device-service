namespace AutoTrainer.Api.Data.Stores;

// The outcome of recording one event. Conflict is non-null when the event was already stored with different
// content: nothing was changed, and the text names the table, the key, the field and both values. A differing
// copy of one event points at a (de)serialization fault, not at data to resolve.
public sealed record WriteResult(string? Conflict = null)
{
    public static WriteResult Ok { get; } = new();

    public static WriteResult From(IReadOnlyCollection<string> conflicts) =>
        conflicts.Count == 0 ? Ok : new WriteResult(string.Join("; ", conflicts));
}
