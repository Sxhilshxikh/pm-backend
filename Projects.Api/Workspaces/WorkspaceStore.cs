using System.Globalization;
using System.Text.Json.Nodes;
using Projects.Api.Domain;
using Projects.Api.Workspaces.Storage;
using Projects.Api.Workspaces.Validation;
using static Projects.Api.Domain.WorkspaceAccess;

namespace Projects.Api.Workspaces;

internal sealed class WorkspaceStore(SqlWorkspaceDatabase database)
{

    public void SeedDemo(string path)
    {
        var demo = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        database.Run(write: true, session =>
        {
            if (session.ReadRecords()["projects"].Count != 0) return false;
            foreach (var module in Modules)
            {
                foreach (var node in demo[module]!.AsArray().Reverse())
                {
                    var row = node!.AsObject().DeepClone().AsObject();
                    row["version"] = 1L;
                    session.SaveRecord(module, row, insert: true);
                }
            }
            return true;
        });
    }

    public int AdvanceScheduledMilestones()
    {
        var today = WorkflowRules.ScheduleToday();
        return database.Run(write: true, session =>
        {
            var records = session.ReadRecords();
            var closed = records["projects"].Where(row => Field(row, "status") == "Closed")
                .Select(row => Field(row, "id")).ToHashSet(StringComparer.Ordinal);
            var system = new ProjectUser("milestone-schedule", "", "Milestone schedule", Administrator, null);
            var count = 0;
            foreach (var row in records["milestones"])
            {
                if (closed.Contains(Field(row, "projectId"))) continue;
                var prior = Field(row, "status");
                var status = WorkflowRules.ScheduledMilestoneStatus(row, today);
                if (status == prior) continue;
                var now = DateTimeOffset.UtcNow;
                row["status"] = status;
                row["version"] = row["version"]!.GetValue<long>() + 1;
                row["updatedByUserId"] = system.Id;
                row["updatedAt"] = now.ToString("O", CultureInfo.InvariantCulture);
                session.SaveRecord("milestones", row, insert: false);
                session.AddAudit(system, "Scheduled", "milestones", Field(row, "id"),
                    Field(row, "projectId"), prior, status, now);
                count++;
            }
            return count;
        });
    }

    public object Workspace(ProjectUser actor, IReadOnlyList<ProjectUser> directory)
    {
        return database.Run(write: false, session =>
        {
            var policy = RolePolicies.EffectiveAccess(session, actor);
            var records = session.ReadRecords();
            var projects = records["projects"].ToDictionary(row => Field(row, "id"));
            var data = new Dictionary<string, List<JsonObject>>();
            foreach (var module in Modules)
            {
                data[module] = !policy.Permissions[module].View ? [] : records[module].Where(row =>
                {
                    var projectId = Field(row, module == "projects" ? "id" : "projectId");
                    return projects.TryGetValue(projectId, out var project) && CanViewProject(actor, project, module) &&
                        (module != "time" || Field(row, "ownerUserId") == actor.Id ||
                            actor.Role != Member && InTeam(actor, Field(project, "team")));
                }).Select(row => row.DeepClone().AsObject()).ToList();
            }
            var projectOptions = !policy.Permissions["projects"].View && policy.CanRead.Length > 0
                ? projects.Values.Where(row => CanViewProject(actor, row, "projects")).Select(row => new
                {
                    id = Field(row, "id"), name = Field(row, "name"), team = Field(row, "team"),
                    type = Field(row, "type"), status = Field(row, "status"),
                    ownerUserId = Field(row, "ownerUserId"), memberIds = Members(row)
                }).ToArray()
                : [];
            var billingAccess = policy.Permissions["billing"];
            var billingTimeOptions = billingAccess.Create || billingAccess.Edit
                ? records["time"].Where(row => Field(row, "status") == "Approved" &&
                    Field(row, "billable") == "Yes" &&
                    projects.TryGetValue(Field(row, "projectId"), out var project) && InTeam(actor, Field(project, "team")))
                    .Select(row => new
                    {
                        id = Field(row, "id"), projectId = Field(row, "projectId"), name = Field(row, "name")
                    }).ToArray()
                : [];
            var users = actor.Role == Administrator ? directory : directory
                .Where(person => person.Team == actor.Team).Select(person => person with { Email = "" }).ToArray();
            var visiblePeople = projects.Values.Where(project => CanViewProject(actor, project, "projects"))
                .SelectMany(project => Members(project).Append(Field(project, "ownerUserId")))
                .ToHashSet(StringComparer.Ordinal);
            var projectAccess = policy.Permissions["projects"];
            var projectPeople = directory.Where(person => projectAccess.Edit || projectAccess.Create ||
                    person.Team == actor.Team || visiblePeople.Contains(person.Id))
                .Select(person => new { person.Id, person.Name, person.Team }).ToArray();
            return new { data, user = actor, users, projectPeople, policy.CanRead, policy.CanCreate, policy.CanWrite,
                policy.CanApprove, projectOptions, billingTimeOptions };
        });
    }

    public JsonObject Save(ProjectUser actor, string module, string? id, JsonObject input,
        IReadOnlyList<ProjectUser> users)
    {
        if (!Modules.Contains(module)) throw new ApiFault(404, "Module not found.");
        return database.Run(write: true, session =>
        {
            var access = RolePolicies.EffectiveAccess(session, actor).Permissions[module];
            if (!(id is null ? access.Create : access.Edit))
                throw new ApiFault(403, "You cannot make this change in this module.");
            var records = session.ReadRecords();
            var previous = id is null ? null : records[module].FirstOrDefault(row => Field(row, "id") == id);
            if (id is not null && previous is null) throw new ApiFault(404, "Record not found.");

            var body = input.DeepClone().AsObject();
            var projectId = module == "projects" ? id : Field(body, "projectId");
            var project = records["projects"].FirstOrDefault(row => Field(row, "id") == projectId);
            var team = module == "projects" ? Field(body, "team").Trim() : Field(project, "team");
            if ((module != "projects" || id is not null) && (project is null || !CanViewProject(actor, project, module)))
                throw new ApiFault(404, "Project not found.");
            var outsideTeam = !InTeam(actor, team);
            if (outsideTeam && !CanWorkAcrossTeams(actor, project, module, previous))
                throw new ApiFault(403, "You cannot make this change on this project.");
            if (previous is not null)
            {
                if (module == "projects" && team != Field(previous, "team"))
                    throw new ApiFault(409, "The responsible team cannot be changed on an existing project.");
                if (module == "projects" && Field(body, "type").Trim() != Field(previous, "type") &&
                    Modules.Skip(1).Any(key => records[key].Any(row => Field(row, "projectId") == projectId)))
                    throw new ApiFault(409, "A project with delivery or financial records cannot change type.");
                if (module != "projects" && projectId != Field(previous, "projectId"))
                    throw new ApiFault(409, "An existing record cannot be moved to a different project.");
            }

            if (actor.Role == Member || outsideTeam)
            {
                if (module == "tasks" && (previous is null || Field(previous, "ownerUserId") != actor.Id))
                    throw new ApiFault(403, "You can update only tasks assigned to you.");
                if (module == "time")
                {
                    if (previous is not null && Field(previous, "ownerUserId") != actor.Id)
                        throw new ApiFault(404, "Time entry not found.");
                    body["ownerUserId"] = actor.Id;
                }
            }
            if (previous is not null && (!TryVersion(body, out var version) || version != previous["version"]!.GetValue<long>()))
                throw new ApiFault(409, "This record changed. Refresh the workspace and try again.");
            if (module != "projects" && Field(project, "status") == "Closed")
                throw new ApiFault(409, "This project is closed. Its records are read-only.");

            var memberId = Field(body, "ownerUserId").Trim();
            if (module is "projects" or "milestones" or "tasks" or "time" or "resources" && memberId.Length > 0)
            {
                var owner = memberId == actor.Id ? actor : users.FirstOrDefault(user => user.Id == memberId);
                if (owner is null || (module != "projects" && owner.Team != team && owner.Id != actor.Id &&
                    !IsAssigned(owner, project)))
                    throw new ApiFault(400, "Choose an account from the responsible team or project roster.");
                body["ownerUserId"] = owner.Id;
                body[module == "resources" ? "name" : "owner"] = owner.Name;
            }
            if (module == "close" && Field(body, "status") == "Closed")
                body["owner"] = actor.Name;

            var saved = WorkflowRules.Normalize(module, body, previous, records, actor);
            if (module == "projects")
                saved["memberIds"] = ReadProjectMembers(body, previous, users);
            if (!access.Approve && RequiresApproval(module, Field(previous, "status"), Field(saved, "status")))
                throw new ApiFault(403, "Your role does not have approval permission in this module.");
            if ((actor.Role == Member || outsideTeam) && module == "tasks")
                DemandMemberTaskFields(saved, previous!);
            if (previous is null)
            {
                id = NextId(module, records[module]);
                projectId ??= id;
            }

            var now = DateTimeOffset.UtcNow;
            var timestamp = now.ToString("O", CultureInfo.InvariantCulture);
            saved["id"] = id;
            saved["version"] = previous is null ? 1L : previous["version"]!.GetValue<long>() + 1;
            saved["createdByUserId"] = previous is null ? actor.Id : Field(previous, "createdByUserId");
            saved["createdAt"] = previous is null ? timestamp : Field(previous, "createdAt");
            saved["updatedByUserId"] = actor.Id;
            saved["updatedAt"] = timestamp;

            session.SaveRecord(module, saved, insert: previous is null);
            session.AddAudit(actor, previous is null ? "Created" : "Updated", module, id!, projectId!,
                Field(previous, "status"), Field(saved, "status"), now);

            if (module == "close" && Field(saved, "status") == "Closed")
            {
                var priorStatus = Field(project, "status");
                project!["status"] = "Closed";
                project["version"] = project["version"]!.GetValue<long>() + 1;
                project["updatedByUserId"] = actor.Id;
                project["updatedAt"] = timestamp;

                session.SaveRecord("projects", project, insert: false);
                session.AddAudit(actor, "Closed", "projects", projectId!, projectId!, priorStatus, "Closed", now);
            }
            return saved;
        });
    }

    private static IEnumerable<string> Members(JsonObject? project) =>
        project?["memberIds"] is JsonArray members
            ? members.OfType<JsonValue>().Select(member => member.GetValue<string>())
            : [];

    private static bool IsAssigned(ProjectUser actor, JsonObject? project) =>
        Field(project, "ownerUserId") == actor.Id || Members(project).Contains(actor.Id);

    private static bool CanViewProject(ProjectUser actor, JsonObject project, string module) =>
        InTeam(actor, Field(project, "team")) ||
        (module is "projects" or "milestones" or "resources" or "tasks" or "time" && IsAssigned(actor, project));

    private static bool CanWorkAcrossTeams(ProjectUser actor, JsonObject? project, string module, JsonObject? previous) =>
        module switch
        {
            "projects" => project is not null && Field(project, "ownerUserId") == actor.Id,
            "tasks" => previous is not null && Field(previous, "ownerUserId") == actor.Id,
            "time" => previous is null || Field(previous, "ownerUserId") == actor.Id,
            _ => false
        };

    private static JsonArray ReadProjectMembers(JsonObject body, JsonObject? previous, IReadOnlyList<ProjectUser> users)
    {
        if (!body.ContainsKey("memberIds"))
            return previous?["memberIds"]?.DeepClone() as JsonArray ?? [];
        if (body["memberIds"] is not JsonArray requested)
            throw new ApiFault(400, "Choose project members from the user list.");
        var selected = new JsonArray();
        var known = users.Select(person => person.Id).ToHashSet(StringComparer.Ordinal);
        var added = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in requested)
        {
            if (entry is not JsonValue value || !value.TryGetValue<string>(out var id) || !known.Contains(id))
                throw new ApiFault(400, "Choose project members from the user list.");
            if (id != Field(body, "ownerUserId") && added.Add(id)) selected.Add(id);
        }
        return selected;
    }

    public List<AuditEntry> Audit(ProjectUser actor, string projectId)
    {
        if (actor.Role == Member) throw new ApiFault(403, "Audit history requires lead or finance access.");
        return database.Run(write: false, session =>
        {
            var project = session.ReadRecords()["projects"].FirstOrDefault(row => Field(row, "id") == projectId);
            if (project is null || !InTeam(actor, Field(project, "team")))
                throw new ApiFault(404, "Project not found.");
            var policy = RolePolicies.EffectiveAccess(session, actor);
            if (!policy.Permissions["projects"].View)
                throw new ApiFault(403, "Project access is required to view audit history.");
            return session.ReadAudit(projectId).Where(entry => policy.CanRead.Contains(entry.Module)).ToList();
        });
    }

    private static bool RequiresApproval(string module, string previous, string status) => module switch
    {
        "projects" => previous == "Pending approval" && status == "Active",
        "tasks" => previous != status && (previous == "Done" || status == "Done"),
        "time" => previous == "Submitted" && status is "Approved" or "Returned",
        "close" => previous != status && status == "Closed",
        _ => false
    };

    private static bool TryVersion(JsonObject body, out long version)
    {
        version = 0;
        return body["version"] is JsonValue value && value.TryGetValue(out version) && version > 0;
    }

    private static string NextId(string module, List<JsonObject> rows)
    {
        var high = rows.Select(row => Field(row, "id").Split('-')[^1])
            .Select(suffix => long.TryParse(suffix, out var number) ? number : 0).DefaultIfEmpty().Max();
        return $"{Prefixes[module]}-{high + 1:D3}";
    }

    private static void DemandMemberTaskFields(JsonObject saved, JsonObject previous)
    {
        foreach (var key in new[] { "name", "projectId", "owner", "ownerUserId", "date", "priority", "dependency" })
        {
            if (Field(saved, key) != Field(previous, key))
                throw new ApiFault(403, "Team members can update the task status and notes only.");
        }
    }
}
