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
    public const string ProjectLead = "ProjectLead";
    public const string Member = "Member";
    public const string Finance = "Finance";

    public static readonly string[] Modules =
        ["projects", "milestones", "resources", "tasks", "time", "costs", "billing", "close"];

    public static readonly string[] Teams = ["Internal Team", "Geometry", "Ravid IT"];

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
        ProjectLead => Modules.Contains(module) && module != "billing",
        Member => module is "tasks" or "time",
        Finance => module is "costs" or "billing",
        _ => false
    };
}
