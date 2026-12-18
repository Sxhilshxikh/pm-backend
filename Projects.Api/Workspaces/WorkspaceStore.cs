using System.Globalization;
using System.Text.Json.Nodes;
using Projects.Api.Domain;
using Projects.Api.Workspaces.Validation;
using static Projects.Api.Domain.WorkspaceAccess;

namespace Projects.Api.Workspaces;

internal sealed class WorkspaceStore
{
    private readonly object gate = new();
    private readonly Dictionary<string, List<JsonObject>> records = Modules.ToDictionary(key => key, _ => new List<JsonObject>());
    private readonly List<AuditEntry> history = [];

    public void SeedDemo(string path)
    {
        var demo = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        lock (gate)
        {
            if (records["projects"].Count != 0) return;
            foreach (var module in Modules)
            {
                foreach (var node in demo[module]!.AsArray().Reverse())
                {
                    var row = node!.AsObject().DeepClone().AsObject();
                    row["version"] = 1L;
                    records[module].Add(row);
                }
            }
        }
    }

    public object Workspace(ProjectUser actor)
    {
        lock (gate)
        {
            var teamsByProject = records["projects"].ToDictionary(row => Field(row, "id"), row => Field(row, "team"));
            var data = new Dictionary<string, List<JsonObject>>();
            foreach (var module in Modules)
            {
                data[module] = !CanRead(actor, module) ? [] : records[module].Where(row =>
                {
                    var projectId = Field(row, module == "projects" ? "id" : "projectId");
                    return teamsByProject.TryGetValue(projectId, out var team) && InTeam(actor, team) &&
                        (actor.Role != Member || module != "time" || Field(row, "ownerUserId") == actor.Id);
                }).Select(row => row.DeepClone().AsObject()).ToList();
            }
            return new { data, user = actor, users = Array.Empty<ProjectUser>(), canRead = Modules.Where(module => CanRead(actor, module)).ToArray(),
                canWrite = Modules.Where(module => CanWrite(actor, module)).ToArray() };
        }
    }

    public JsonObject Save(ProjectUser actor, string module, string? id, JsonObject input)
    {
        if (!Modules.Contains(module)) throw new ApiFault(404, "Module not found.");
        if (!CanWrite(actor, module)) throw new ApiFault(403, "You cannot make changes in this module.");
        lock (gate)
        {
            var previous = id is null ? null : records[module].FirstOrDefault(row => Field(row, "id") == id);
            if (id is not null && previous is null) throw new ApiFault(404, "Record not found.");

            var body = input.DeepClone().AsObject();
            var projectId = module == "projects" ? id : Field(body, "projectId");
            var project = records["projects"].FirstOrDefault(row => Field(row, "id") == projectId);
            var team = module == "projects" ? Field(body, "team").Trim() : Field(project, "team");
            if ((module != "projects" || id is not null) && (project is null || !InTeam(actor, Field(project, "team"))))
                throw new ApiFault(404, "Project not found.");
            if (actor.Role != Administrator && !InTeam(actor, team))
                throw new ApiFault(403, "You cannot save records for this team.");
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

            if (actor.Role == Member)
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
                var owner = memberId == actor.Id ? actor : null;
                if (owner is null || (owner.Team != team && owner.Id != actor.Id))
                    throw new ApiFault(400, "Choose a team member assigned to this project team.");
                body["ownerUserId"] = owner.Id;
                body[module == "resources" ? "name" : "owner"] = owner.Name;
            }
            if (module == "close" && Field(body, "status") == "Closed")
                body["owner"] = actor.Name;

            var saved = WorkflowRules.Normalize(module, body, previous, records, actor);
            if (actor.Role == Member && module == "tasks")
                DemandMemberTaskFields(saved, previous!);
            if (previous is null)
            {
                id = NextId(module, records[module]);
                projectId ??= id;
            }

            var timestamp = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            saved["id"] = id;
            saved["version"] = previous is null ? 1L : previous["version"]!.GetValue<long>() + 1;
            saved["createdByUserId"] = previous is null ? actor.Id : Field(previous, "createdByUserId");
            saved["createdAt"] = previous is null ? timestamp : Field(previous, "createdAt");
            saved["updatedByUserId"] = actor.Id;
            saved["updatedAt"] = timestamp;

            if (previous is null) records[module].Insert(0, saved);
            else records[module][records[module].IndexOf(previous)] = saved;
            AddAudit(actor, previous is null ? "Created" : "Updated", module, id!, projectId!,
                Field(previous, "status"), Field(saved, "status"), timestamp);

            if (module == "close" && Field(saved, "status") == "Closed")
            {
                var priorStatus = Field(project, "status");
                project!["status"] = "Closed";
                project["version"] = project["version"]!.GetValue<long>() + 1;
                project["updatedByUserId"] = actor.Id;
                project["updatedAt"] = timestamp;

                AddAudit(actor, "Closed", "projects", projectId!, projectId!, priorStatus, "Closed", timestamp);
            }
            return saved.DeepClone().AsObject();
        }
    }

    public List<AuditEntry> Audit(ProjectUser actor, string projectId)
    {
        if (actor.Role == Member) throw new ApiFault(403, "Audit history requires lead or finance access.");
        lock (gate)
        {
            var project = records["projects"].FirstOrDefault(row => Field(row, "id") == projectId);
            if (project is null || !InTeam(actor, Field(project, "team")))
                throw new ApiFault(404, "Project not found.");
            return history.Where(entry => entry.ProjectId == projectId).Reverse().Take(200).ToList();
        }
    }

    private void AddAudit(ProjectUser user, string action, string module, string id, string projectId,
        string before, string after, string timestamp)
    {
        history.Add(new AuditEntry(history.Count + 1L, user.Id, user.Name, action, module, id, projectId,
            Optional(before), Optional(after), timestamp));
    }

    private static string? Optional(string value) => value.Length == 0 ? null : value;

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
