using System.Text.Json.Nodes;
using Projects.Api.Authentication;
using Projects.Api.Domain;
using Projects.Api.Workspaces;
using static Projects.Api.Authentication.ProjectAuthentication;
using static Projects.Api.Domain.WorkspaceAccess;

namespace Projects.Api.Endpoints;

internal static class WorkspaceEndpoints
{
    public static void MapWorkspace(this WebApplication app, WorkspaceStore store, WorkspaceAccounts accounts)
    {
        app.MapGet("/api/health", () => Results.Ok(new { status = "ok" }));
        var api = app.MapGroup("/api").RequireAuthorization();
        api.MapGet("/workspace", async (HttpContext context) =>
        {
            var actor = CurrentActor(context);
            return Results.Ok(store.Workspace(actor, await accounts.ListAsync(ProjectUser.Local, context.RequestAborted)));
        });
        api.MapPost("/records/{module}", async (string module, JsonObject record, HttpContext context) =>
        {
            var actor = CurrentActor(context);
            var users = await accounts.ListAsync(ProjectUser.Local, context.RequestAborted);
            return Results.Json(store.Save(actor, module, null, record, users), statusCode: StatusCodes.Status201Created);
        });
        api.MapPut("/records/{module}/{id}", async (string module, string id, JsonObject record, HttpContext context) =>
        {
            var actor = CurrentActor(context);
            var users = await accounts.ListAsync(ProjectUser.Local, context.RequestAborted);
            return Results.Ok(store.Save(actor, module, id, record, users));
        });
        api.MapGet("/audit", (string projectId, HttpContext context) =>
            Results.Ok(store.Audit(CurrentActor(context), projectId)));
    }

    public static void MapWorkspaceUsers(this WebApplication app, WorkspaceAccounts accounts, RolePolicies policies)
    {
        app.MapGet("/api/roles", (HttpContext context) =>
        {
            DemandAdministrator(CurrentActor(context));
            return Results.Ok(policies.List());
        }).RequireAuthorization();
        app.MapPut("/api/roles/{role}/permissions", (string role, ChangeRolePermissions input, HttpContext context) =>
        {
            DemandAdministrator(CurrentActor(context));
            return Results.Ok(policies.Save(role, input));
        }).RequireAuthorization();

        var api = app.MapGroup("/api/users").RequireAuthorization();
        api.MapGet("", async (HttpContext context) =>
        {
            var actor = CurrentActor(context);
            DemandAdministrator(actor);
            return Results.Ok(await accounts.ListAsync(actor, context.RequestAborted));
        });
        api.MapPost("", async (CreateWorkspaceUser input, HttpContext context) =>
        {
            var actor = CurrentActor(context);
            DemandAdministrator(actor);
            var user = await accounts.CreateAsync(actor, input, context.RequestAborted);
            return Results.Json(user, statusCode: StatusCodes.Status201Created);
        });
        api.MapPut("/{id}/role", async (string id, ChangeWorkspaceRole input, HttpContext context) =>
        {
            var actor = CurrentActor(context);
            DemandAdministrator(actor);
            return Results.Ok(await accounts.ChangeRoleAsync(actor, id, input, context.RequestAborted));
        });
        api.MapGet("/{id}/module-access", async (string id, HttpContext context) =>
            Results.Ok(policies.ReadUserAccess(await FindAccessTarget(accounts, id, context))));
        api.MapPut("/{id}/module-access", async (string id, UserModuleAccess input, HttpContext context) =>
            Results.Ok(policies.SaveUserAccess(await FindAccessTarget(accounts, id, context), input)));
    }

    private static async Task<ProjectUser> FindAccessTarget(WorkspaceAccounts accounts, string id, HttpContext context)
    {
        DemandAdministrator(CurrentActor(context));
        var account = await accounts.FindByIdAsync(id, context.RequestAborted);
        if (account is null) throw new ApiFault(404, "User not found.");
        return account.WorkspaceUser;
    }
}
