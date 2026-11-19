using AutoTrainer.Api.ApiTypes;
using AutoTrainer.Api.Auth;
using Xunit;

namespace AutoTrainer.Api.Tests.Auth;

public class CommandPermissionsTests
{
    private static readonly ApiCommandKind[] Reads =
        [ApiCommandKind.GetConfiguration, ApiCommandKind.GetStatus, ApiCommandKind.GetAnimals];

    private static readonly ApiCommandKind[] Emergencies = [ApiCommandKind.EmergencyStop,
        ApiCommandKind.EmergencyResume];

    [Fact]
    public void Required_ReadKinds_AreOpen()
    {
        Assert.All(Reads, kind => Assert.Null(CommandPermissions.Required(kind)));
    }

    [Fact]
    public void Required_EmergencyKinds_NeedEmergencyCommands()
    {
        Assert.All(Emergencies, kind => Assert.Equal(Permission.EmergencyCommands, CommandPermissions.Required(kind)));
    }

    // Iterated rather than named, so None, UserDefined and the [Obsolete] kinds are covered without CS0618.
    [Fact]
    public void Required_EveryOtherDefinedKind_NeedsDeviceControl()
    {
        var others = Enum.GetValues<ApiCommandKind>().Except(Reads).Except(Emergencies).ToList();

        Assert.NotEmpty(others);
        Assert.All(others, kind => Assert.Equal(Permission.DeviceControl, CommandPermissions.Required(kind)));
    }

    [Fact]
    public void Required_UndefinedValue_NeedsDeviceControl()
    {
        Assert.Equal(Permission.DeviceControl, CommandPermissions.Required((ApiCommandKind)12345));
    }
}
