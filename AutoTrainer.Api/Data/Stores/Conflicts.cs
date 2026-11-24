namespace AutoTrainer.Api.Data.Stores;

// Builds the conflict text a store returns when an event is already stored with different content.
internal static class Conflicts
{
    public static void Compare<T>(List<string> conflicts, string table, EventIdentity evt, string field,
        T stored, T incoming) =>
        Compare(conflicts, table, $"({evt.OccurredAt:O}, {evt.EventIndex})", field, stored, incoming);

    public static void Compare<T>(List<string> conflicts, string table, string key, string field,
        T stored, T incoming)
    {
        if (!EqualityComparer<T>.Default.Equals(stored, incoming))
            conflicts.Add(Describe(table, key, field, stored, incoming));
    }

    public static string Describe<T>(string table, string key, string field, T stored, T incoming) =>
        $"{table} {key}: {field} stored '{Format(stored)}', incoming '{Format(incoming)}'";

    private static string Format<T>(T value) => value switch
    {
        null => "null",
        DateTime d => d.ToString("O", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? ""
    };
}
