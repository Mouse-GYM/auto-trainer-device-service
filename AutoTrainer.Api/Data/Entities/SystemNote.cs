namespace AutoTrainer.Api.Data.Entities;

// One device-level system note. No animal column: the device is a singleton, so the table is the log.
public class SystemNote : SoftDeleteEntity
{
    public string Body { get; set; } = "";

    // The Cognito sub of the caller who created the note; null for notes written before sign-in existed.
    public string? AuthorId { get; set; }

    // The sub of a caller who last edited, or deleted, this note only because they may manage any note.
    // Cleared when the author next edits or deletes it; never set when the author acts.
    public string? AdminActionId { get; set; }
}
