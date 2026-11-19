using AutoTrainer.Api.Data.Stores;
using Xunit;

namespace AutoTrainer.Api.Tests.Data.Stores;

public class NoteOwnershipTests
{
    [Theory]
    [InlineData("a", "a", false, true, null)]
    [InlineData("a", "a", true, true, null)]
    [InlineData("a", "b", false, false, null)]
    [InlineData("a", "b", true, true, "b")]
    [InlineData(null, "b", false, false, null)]
    [InlineData(null, "b", true, true, "b")]
    public void TryAuthorize_Matrix(string? authorId, string actorId, bool mayManage, bool allowed,
        string? adminActionId)
    {
        var result = NoteOwnership.TryAuthorize(authorId, new NoteActor(actorId, mayManage), out var actual);

        Assert.Equal(allowed, result);

        if (allowed)
            Assert.Equal(adminActionId, actual);
    }
}
