namespace AutoTrainer.Api.Auth;

public static class GroupPermissions
{
    // The only place group names appear. Callers get the union over all of their groups, so neither
    // one-group-per-user nor today's hierarchy is assumed anywhere else.
    private static readonly IReadOnlyDictionary<string, Permission[]> Grants =
        new Dictionary<string, Permission[]>(StringComparer.Ordinal)
        {
            ["Viewer"] = [],
            ["Technician"] = [Permission.WriteNotes, Permission.EmergencyCommands],
            ["Researcher"] = [Permission.WriteNotes, Permission.EmergencyCommands, Permission.DeviceControl],
            ["Admin"] =
            [
                Permission.WriteNotes, Permission.EmergencyCommands, Permission.DeviceControl,
                Permission.ManageAnyNote,
            ],
        };

    public static bool AnyGrants(IEnumerable<string> groups, Permission permission) =>
        groups.Any(g => Grants.TryGetValue(g, out var granted) && granted.Contains(permission));
}
