using Projects.Api.Domain;
using Projects.Api.Workspaces.Storage;
using static Projects.Api.Domain.WorkspaceAccess;

namespace Projects.Api.Workspaces;

internal sealed record RoleModuleAccess(bool View, bool Create, bool Edit, bool Approve);
internal sealed record ChangeRolePermissions(int Revision, Dictionary<string, RoleModuleAccess>? Permissions);
internal sealed record UserModuleAccess(int Revision, Dictionary<string, string> Grants);

internal sealed record RolePolicy(string Role, int Revision, Dictionary<string, RoleModuleAccess> Permissions,
    Dictionary<string, RoleModuleAccess> Defaults)
{
    public bool Editable => CanAssignRole(Role);
    public string[] CanRead => Modules.Where(module => Permissions[module].View).ToArray();
    public string[] CanCreate => Modules.Where(module => Permissions[module].Create).ToArray();
    public string[] CanWrite => Modules.Where(module => Permissions[module].Edit).ToArray();
    public string[] CanApprove => Modules.Where(module => Permissions[module].Approve).ToArray();
}

internal sealed class RolePolicies(SqlWorkspaceDatabase database)
{
    public static RolePolicy EffectiveAccess(SqlWorkspaceSession session, ProjectUser user)
    {
        var policy = Read(session, user.Role);
        foreach (var (module, level) in session.ReadUserModuleAccess(user.Id).Grants)
        {
            var access = policy.Permissions[module];
            var manage = level == "manage";
            policy.Permissions[module] = access with
            {
                View = true,
                Create = access.Create || (manage && (user.Role != Member || module != "tasks")),
                Edit = access.Edit || manage
            };
        }
        return policy;
    }

    public UserModuleAccess ReadUserAccess(ProjectUser user) =>
        database.Run(write: false, session => session.ReadUserModuleAccess(user.Id));

    public UserModuleAccess SaveUserAccess(ProjectUser user, UserModuleAccess input)
    {
        if (input.Grants is null || input.Grants.Any(grant =>
                !Modules.Contains(grant.Key) || grant.Value is not ("view" or "manage")))
            throw new ApiFault(400, "Choose View or Manage for each extra module.");

        return database.Run(write: true, session =>
        {
            var current = session.ReadUserModuleAccess(user.Id);
            if (input.Revision != current.Revision)
                throw new ApiFault(409, "Module access changed. Reopen the editor and try again.");
            var saved = input with { Revision = current.Revision + 1 };
            session.SaveUserModuleAccess(user.Id, saved);
            return saved;
        });
    }

    public static RolePolicy Read(SqlWorkspaceSession session, string role)
    {
        var actor = ProjectUser.Local with { Role = role };
        var defaults = Modules.ToDictionary(module => module, module =>
            new RoleModuleAccess(CanRead(actor, module),
                CanWrite(actor, module) && (role != Member || module != "tasks"),
                CanWrite(actor, module), CanApprove(role, module)));
        var (revision, saved) = session.ReadRolePermissions(role);
        var effective = defaults.ToDictionary(pair => pair.Key, pair =>
        {
            var limits = pair.Value;
            if (saved is null || !saved.TryGetValue(pair.Key, out var access)) return limits;
            var view = limits.View && access.View;
            var edit = view && limits.Edit && access.Edit;
            return new RoleModuleAccess(view, view && limits.Create && access.Create,
                edit, edit && limits.Approve && access.Approve);
        });
        return new RolePolicy(role, revision, effective, defaults);
    }

    public RolePolicy[] List() => database.Run(write: false, session =>
        Roles.Select(role => Read(session, role)).ToArray());

    public RolePolicy Save(string role, ChangeRolePermissions input)
    {
        if (!CanAssignRole(role))
            throw new ApiFault(404, "Role not found.");
        return database.Run(write: true, session =>
        {
            var current = Read(session, role);
            if (input.Revision != current.Revision)
                throw new ApiFault(409, "Permissions changed. Reload the page and try again.");
            var requested = input.Permissions;
            if (requested is null || requested.Count != Modules.Length || Modules.Any(module =>
                    !requested.TryGetValue(module, out var access) || access is null ||
                    !WithinLimits(access, current.Defaults[module])))
                throw new ApiFault(400, "Choose supported permissions for every module.");
            if (role != Administrator && !requested["projects"].View && Modules.Skip(1).Any(module => requested[module].View))
                throw new ApiFault(400, "Enable Project initiation access to use other project modules.");

            session.SaveRolePermissions(role, current.Revision + 1, requested);
            return Read(session, role);
        });
    }

    private static bool WithinLimits(RoleModuleAccess access, RoleModuleAccess limits) =>
        (!access.View || limits.View) && (!access.Create || limits.Create && access.View) &&
        (!access.Edit || limits.Edit && access.View) &&
        (!access.Approve || limits.Approve && access.Edit);
}
