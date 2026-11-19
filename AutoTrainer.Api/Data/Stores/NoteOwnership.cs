namespace AutoTrainer.Api.Data.Stores;

// The caller editing or deleting a note. MayManageAnyNote lets them act on a note someone else wrote.
public readonly record struct NoteActor(string Id, bool MayManageAnyNote);

internal static class NoteOwnership
{
    // False when the caller may not touch the note. Otherwise adminActionId is what the row's AdminActionId
    // must hold after this action: null when the author acts, the caller's id when they act on someone
    // else's note under MayManageAnyNote.
    public static bool TryAuthorize(string? authorId, NoteActor actor, out string? adminActionId)
    {
        if (authorId == actor.Id)
        {
            adminActionId = null;
            return true;
        }

        adminActionId = actor.MayManageAnyNote ? actor.Id : null;
        return actor.MayManageAnyNote;
    }
}
