using System.Text.Json.Nodes;

namespace Projects.Api.Domain;

public sealed record ProjectUser(string Id, string Email, string Name, string Role, string? Team)
{
    public static ProjectUser Local { get; } = new("local-workspace", "", "Local workspace", "Administrator", null);
}

public sealed record AuditEntry(long Id, string ActorId, string Actor, string Action, string Module,
    string RecordId, string ProjectId, string? PreviousStatus, string? Status, string Timestamp);

public sealed class ApiFault(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

internal static class WorkspaceAccess
{
    public const string Administrator = "Administrator";
    public const string ProjectManager = "ProjectManager";
    public const string ProjectLead = "ProjectLead";
    public const string Member = "Member";
    public const string Finance = "Finance";
    public static readonly string[] Roles = [Administrator, ProjectManager, ProjectLead, Member, Finance];

    public static bool CanAssignRole(string? role) => role is Administrator or ProjectManager or ProjectLead or Member or Finance;

    public static readonly string[] Modules =
        ["projects", "milestones", "resources", "tasks", "time", "costs", "billing", "close"];

    public const string AmnikonTeam = "Amnikon";
    internal const string PreviousAmnikonTeam = "Internal Team";
    public static readonly string[] Teams = [AmnikonTeam, "Geometry", "Ravid IT"];

    public static readonly IReadOnlyDictionary<string, string> Prefixes = new Dictionary<string, string>
    {
        ["projects"] = "PRJ", ["milestones"] = "MS", ["resources"] = "RES", ["tasks"] = "TASK",
        ["time"] = "TIME", ["costs"] = "COST", ["billing"] = "BILL", ["close"] = "CLOSE"
    };

    public static string Field(JsonObject? row, string key) =>
        row?[key] is JsonValue value && value.TryGetValue<string>(out var result) ? result : "";

    public static bool InTeam(ProjectUser user, string? team) =>
        user.Role == Administrator || (user.Role == Finance && user.Team is null) ||
        user.Team is not null && user.Team == team;

    public static bool CanRead(ProjectUser user, string module) =>
        Modules.Contains(module) && (user.Role != Member || module is not ("costs" or "billing" or "close"));

    public static bool CanWrite(ProjectUser user, string module) => user.Role switch
    {
        Administrator => Modules.Contains(module),
        ProjectManager or ProjectLead => Modules.Contains(module) && module != "billing",
        Member => module is "tasks" or "time",
        Finance => module is "costs" or "billing",
        _ => false
    };

    public static bool CanApprove(string role, string module) => module switch
    {
        "projects" => role is Administrator or ProjectManager,
        "tasks" or "time" or "close" => role is Administrator or ProjectManager or ProjectLead,
        _ => false
    };

    public static void DemandAdministrator(ProjectUser actor)
    {
        if (actor.Role != Administrator)
            throw new ApiFault(403, "Only an administrator can manage users.");
    }
}
