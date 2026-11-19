using AutoTrainer.Api.ApiTypes;

namespace AutoTrainer.Api.Auth;

public static class CommandPermissions
{
    // Null: a read, open to anyone. Every kind not listed -- None, UserDefined, the obsolete acquisition
    // kinds, and any kind added later -- needs DeviceControl until someone classifies it.
    public static Permission? Required(ApiCommandKind kind) => kind switch
    {
        ApiCommandKind.GetConfiguration or ApiCommandKind.GetStatus or ApiCommandKind.GetAnimals => null,
        ApiCommandKind.EmergencyStop or ApiCommandKind.EmergencyResume => Permission.EmergencyCommands,
        _ => Permission.DeviceControl,
    };
}
