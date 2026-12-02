namespace CoreKit.Access.Constants;

/// <summary>The permissions Access itself uses. They are added to every catalog automatically.</summary>
public static class AccessPermissionNames
{
    public const string RolesRead = "access.roles.read";
    public const string RolesManage = "access.roles.manage";
    public const string AssignmentsRead = "access.assignments.read";
    public const string AssignmentsManage = "access.assignments.manage";
    public const string AuditRead = "access.audit.read";

    /// <summary>Add or remove platform members (grant/revoke platform membership).</summary>
    public const string PlatformMembersManage = "platform.members.manage";

    public static IReadOnlyList<AccessPermissionDefinition> All { get; } = new List<AccessPermissionDefinition>
    {
        new(RolesRead, "View roles and the permission list", AccessPermissionScope.Both, true),
        new(RolesManage, "Create, change and delete roles", AccessPermissionScope.Both, true),
        new(AssignmentsRead, "View which roles a person holds", AccessPermissionScope.Both, true),
        new(AssignmentsManage, "Give and remove roles", AccessPermissionScope.Both, true),
        new(AuditRead, "View the history of role and permission changes", AccessPermissionScope.Both, true),
        new(PlatformMembersManage, "Add or remove platform members", AccessPermissionScope.PlatformOnly, true)
    };
}
