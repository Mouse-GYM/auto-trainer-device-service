namespace AutoTrainer.Api.Data.Entities;

// One behavior note for one registry animal. No navigation property in either direction: every query is
// Where(n => n.AnimalId == ...), and a required navigation into the soft-delete-filtered Animal is what would
// trip EF's model-validation warning.
public class BehaviorNote : SoftDeleteEntity
{
    public int AnimalId { get; set; }

    public string Body { get; set; } = "";

    // The Cognito sub of the caller who created the note; null for notes written before sign-in existed.
    public string? AuthorId { get; set; }

    // The sub of a caller who last edited, or deleted, this note only because they may manage any note.
    // Cleared when the author next edits or deletes it; never set when the author acts.
    public string? AdminActionId { get; set; }
}
