using System.Security.Claims;
using AutoTrainer.Api.Auth;
using Xunit;

namespace AutoTrainer.Api.Tests.Auth;

public class GroupPermissionsTests
{
    // The test's own copy of the agreed matrix, so a change to the production table has to be made twice.
    private static readonly Dictionary<string, Permission[]> Expected = new()
    {
        ["Viewer"] = [],
        ["Technician"] = [Permission.WriteNotes, Permission.EmergencyCommands],
        ["Researcher"] = [Permission.WriteNotes, Permission.EmergencyCommands, Permission.DeviceControl],
        ["Admin"] = [Permission.WriteNotes, Permission.EmergencyCommands, Permission.DeviceControl,
            Permission.ManageAnyNote],
    };

    [Fact]
    public void HasPermission_EachGroup_MatchesTheAgreedMatrix()
    {
        foreach (var (group, granted) in Expected)
        {
            var user = TestUsers.Signed("sub-1", group);

            foreach (var permission in Enum.GetValues<Permission>())
                Assert.True(granted.Contains(permission) == user.HasPermission(permission), $"{group} / {permission}");
        }
    }

    [Fact]
    public void HasPermission_SeveralGroups_IsTheUnion()
    {
        var user = TestUsers.Signed("sub-1", "Viewer", "Researcher");

        Assert.True(user.HasPermission(Permission.DeviceControl));
        Assert.False(user.HasPermission(Permission.ManageAnyNote));
    }

    [Fact]
    public void HasPermission_UnknownGroup_GrantsNothing()
    {
        var user = TestUsers.Signed("sub-1", "Janitor");

        Assert.All(Enum.GetValues<Permission>(), p => Assert.False(user.HasPermission(p)));
    }

    [Fact]
    public void HasPermission_GroupNamesAreCaseSensitive()
    {
        Assert.False(TestUsers.Signed("sub-1", "admin").HasPermission(Permission.ManageAnyNote));
    }

    [Fact]
    public void HasPermission_UnauthenticatedPrincipal_GrantsNothingEvenWithAGroupsClaim()
    {
        var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim(CognitoClaims.Groups, "Admin")]));

        Assert.False(user.HasPermission(Permission.WriteNotes));
    }

    [Fact]
    public void HasPermission_NullPrincipal_IsFalse()
    {
        Assert.False(((ClaimsPrincipal?)null).HasPermission(Permission.WriteNotes));
    }

    [Fact]
    public void CallerId_Anonymous_IsNull()
    {
        Assert.Null(TestUsers.Anonymous.CallerId());
    }

    [Fact]
    public void CallerId_Signed_IsTheSub()
    {
        Assert.Equal("sub-1", TestUsers.Signed("sub-1", "Viewer").CallerId());
    }
}
