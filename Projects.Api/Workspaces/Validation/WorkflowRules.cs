using System.Text.Json.Nodes;
using Projects.Api.Domain;

namespace Projects.Api.Workspaces.Validation;

internal static partial class WorkflowRules
{
    public static JsonObject Normalize(
        string module,
        JsonObject input,
        JsonObject? previous,
        IReadOnlyDictionary<string, List<JsonObject>> workspace,
        ProjectUser actor)
    {
        var row = new JsonObject
        {
            ["name"] = Text(input, "name", "Name", 180)
        };

        if (module == "projects")
        {
            NormalizeProject(input, row, previous, actor);
            return row;
        }

        row["date"] = Date(input);
        var projectId = Text(input, "projectId", "Project", 100);
        var project = Find(workspace, "projects", projectId) ?? throw Conflict("Choose an existing project.");
        var priorProject = Find(workspace, "projects", String(previous, "projectId"));
        if (String(project, "status") == "Closed" || String(priorProject, "status") == "Closed")
            throw Conflict("This project is closed. Its records are read-only.");

        row["projectId"] = projectId;
        row["notes"] = Text(input, "notes", "Notes", 4_000, required: false);

        switch (module)
        {
            case "milestones":
                Owner(input, row, "Owner");
                row["status"] = Choice(input, "status", "Status", "Planned", "In progress", "At risk", "Complete");
                var milestoneStart = Date(input, "startDate", "Start date",
                    required: previous is null || input.ContainsKey("startDate") || String(previous, "startDate").Length > 0);
                if (milestoneStart.Length > 0)
                {
                    if (string.CompareOrdinal(milestoneStart, String(row, "date")) > 0)
                        throw Invalid("Due date must be on or after the start date.");
                    row["startDate"] = milestoneStart;
                    row["status"] = ScheduledMilestoneStatus(row, ScheduleToday());
                }
                break;
            case "resources":
                row["role"] = Text(input, "role", "Role", 100);
                row["planned"] = Number(input, "planned", "Allocated hours", 0, 168);
                row["capacity"] = Number(input, "capacity", "Available hours", 0, 168);
                CopyOwnerId(input, row);
                break;
            case "tasks":
                NormalizeTask(input, row, previous, workspace, actor);
                break;
            case "time":
                NormalizeTime(input, row, previous, project, workspace, actor);
                break;
            case "costs":
                row["category"] = Choice(input, "category", "Category", "Service", "Equipment", "Travel", "Other");
                row["amount"] = Money(input, "amount", "Cost");
                row["status"] = Choice(input, "status", "Status", "Planned", "Allocated", "Incurred");
                break;
            case "billing":
                NormalizeBilling(input, row, previous, project, workspace);
                break;
            case "close":
                NormalizeClosure(input, row, previous, project, workspace, actor);
                break;
            default:
                throw new ApiFault(404, "The module was not found.");
        }

        return row;
    }

    internal static DateOnly ScheduleToday() =>
        DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromMinutes(330)).DateTime);

    internal static string ScheduledMilestoneStatus(JsonObject row, DateOnly today)
    {
        var status = String(row, "status");
        if (status == "Complete") return status;
        if (!DateOnly.TryParseExact(String(row, "startDate"), "yyyy-MM-dd", out var start) ||
            !DateOnly.TryParseExact(String(row, "date"), "yyyy-MM-dd", out var due) || start > due)
            return status;
        if (today < start) return "Planned";
        return today > due ? "At risk" : "In progress";
    }

    private static void NormalizeProject(JsonObject input, JsonObject row, JsonObject? previous, ProjectUser actor)
    {
        var status = Choice(input, "status", "Status", "Draft", "Pending approval", "Active", "On hold");
        var type = Choice(input, "type", "Project type", "Internal", "Client");
        var client = type == "Client" ? Text(input, "client", "Client company", 180) : "";
        var scope = Text(input, "scope", "Goal and agreed scope", 4_000, required: status is "Pending approval" or "Active" or "On hold");
        var prior = String(previous, "status");

        if (prior == "Closed")
            throw Conflict("This project is closed and read-only.");

        var valid = prior == status || (prior, status) is
            ("", "Draft" or "Pending approval") or
            ("Draft", "Pending approval") or
            ("Pending approval", "Draft" or "Active") or
            ("Active", "On hold") or ("On hold", "Active");
        if (!valid)
            throw Conflict("Submit the project for approval before activating it. Use Margin & close to close it.");
        if (prior == "Pending approval" && status == "Active" && !WorkspaceAccess.CanApprove(actor.Role, "projects"))
            throw Forbidden("A project manager or administrator must approve the project.");
        if (prior is "Active" or "On hold" &&
            (String(previous, "type") != type || String(previous, "client") != client))
            throw Conflict("Keep the type and client of an approved project unchanged.");

        row["status"] = status;
        row["type"] = type;
        row["client"] = client;
        row["scope"] = scope;
        row["team"] = Choice(input, "team", "Team", WorkspaceAccess.Teams);
        row["health"] = Choice(input, "health", "Health", "On track", "At risk", "Off track");
        var start = Date(input, "startDate", "Start date",
            required: previous is null || input.ContainsKey("startDate"));
        if (start.Length == 0) start = String(previous, "startDate");
        var end = input.ContainsKey("estimatedEndDate") || previous is null
            ? Date(input, "estimatedEndDate", "Estimated end date")
            : Date(input, "date", "Estimated end date");
        if (start.Length > 0 && string.CompareOrdinal(start, end) > 0)
            throw Invalid("Estimated end date must be on or after the start date.");
        if (start.Length > 0) row["startDate"] = start;
        row["estimatedEndDate"] = end;
        row["date"] = end;
        Owner(input, row, "Project lead");
    }

    private static void NormalizeTask(
        JsonObject input,
        JsonObject row,
        JsonObject? previous,
        IReadOnlyDictionary<string, List<JsonObject>> workspace,
        ProjectUser actor)
    {
        var status = Choice(input, "status", "Status", "To do", "In progress", "In review", "Blocked", "Done");
        var dependency = Text(input, "dependency", "Depends on task", 100, required: false);
        var id = String(previous, "id");
        var projectId = String(row, "projectId");
        var prior = String(previous, "status");

        if (status == "Blocked" && String(row, "notes").Length == 0)
            throw Invalid("Add the reason this task is blocked.");

        var valid = prior == status || (prior, status) is
            ("", "To do" or "In progress" or "Blocked") or
            ("To do", "In progress" or "Blocked") or
            ("In progress", "To do" or "In review" or "Blocked") or
            ("In review", "In progress" or "Blocked" or "Done") or
            ("Blocked", "To do" or "In progress") or
            ("Done", "To do" or "In progress");
        if (!valid)
            throw Conflict("Move the task through In progress and In review before marking it Done.");
        if ((prior != status && status == "Done" || prior == "Done" && status != prior) &&
            !WorkspaceAccess.CanApprove(actor.Role, "tasks"))
            throw Forbidden("Only a project lead, project manager, or administrator can accept or reopen a completed task.");

        if (previous is not null)
        {
            var dependents = Records(workspace, "tasks").Where(task => String(task, "dependency") == id);
            if (String(previous, "projectId") != projectId && dependents.Any())
                throw Conflict("Move the dependent tasks first or remove their dependency before moving this task.");
            if (prior == "Done" && status != prior &&
                dependents.Any(task => String(task, "status") is "In progress" or "In review" or "Done"))
                throw Conflict("Move active or completed dependent tasks back to To do before reopening this task.");
        }

        if (dependency.Length > 0)
        {
            var visited = new HashSet<string>(StringComparer.Ordinal) { id };
            var current = dependency;
            while (current.Length > 0)
            {
                if (!visited.Add(current))
                    throw Conflict("Choose a dependency that does not lead back to this task.");
                var prerequisite = Find(workspace, "tasks", current);
                if (prerequisite is null || String(prerequisite, "projectId") != projectId)
                    throw Conflict("Choose a prerequisite task from the same project.");
                if (current == dependency && status is ("In progress" or "In review" or "Done") &&
                    String(prerequisite, "status") != "Done")
                    throw Conflict("Complete the prerequisite task before moving this task forward.");
                current = String(prerequisite, "dependency");
            }
        }

        row["status"] = status;
        row["dependency"] = dependency;
        row["priority"] = Choice(input, "priority", "Priority", "Normal", "High", "Low");
        Owner(input, row, "Assignee");
    }

}
