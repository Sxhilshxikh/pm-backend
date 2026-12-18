using System.Text.Json.Nodes;
using Projects.Api.Domain;
using Projects.Api.Workspaces;

namespace Projects.Api.Endpoints;

internal static class WorkspaceEndpoints
{
    public static void MapWorkspace(this WebApplication app, WorkspaceStore store)
    {
        app.MapGet("/api/health", () => Results.Ok(new { status = "ok" }));
        var api = app.MapGroup("/api");
        var actor = ProjectUser.Local;
        api.MapGet("/workspace", () => Results.Ok(store.Workspace(actor)));
        api.MapPost("/records/{module}", (string module, JsonObject record) =>
            Results.Json(store.Save(actor, module, null, record), statusCode: StatusCodes.Status201Created));
        api.MapPut("/records/{module}/{id}", (string module, string id, JsonObject record) =>
            Results.Ok(store.Save(actor, module, id, record)));
        api.MapGet("/audit", (string projectId) => Results.Ok(store.Audit(actor, projectId)));
    }
}
