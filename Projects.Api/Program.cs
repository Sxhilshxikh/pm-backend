using Microsoft.AspNetCore.HttpOverrides;
using Projects.Api.Authentication;
using Projects.Api.Endpoints;
using Projects.Api.Middleware;
using Projects.Api.Workspaces;
using Projects.Api.Workspaces.Storage;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 128 * 1024);
builder.Services.AddProblemDetails();
var microsoftSignIn = MicrosoftSignIn.ReadConfiguration(builder.Configuration);
builder.Services.AddProjectAuthentication(microsoftSignIn);
var userConnection = builder.Configuration.GetConnectionString("Users");
if (string.IsNullOrWhiteSpace(userConnection))
    throw new InvalidOperationException("Configure ConnectionStrings:Users before starting the API.");
var accounts = new WorkspaceAccounts(userConnection);
builder.Services.AddSingleton(accounts);

var app = builder.Build();
var connectionString = builder.Configuration.GetConnectionString("Projects");
if (string.IsNullOrWhiteSpace(connectionString))
    throw new InvalidOperationException("Configure ConnectionStrings:Projects before starting the API.");

var database = new SqlWorkspaceDatabase(connectionString);
database.Initialize();
accounts.Initialize();
var store = new WorkspaceStore(database);
if (builder.Configuration.GetValue("Projects:UseSampleData", true))
    store.SeedDemo(Path.Combine(AppContext.BaseDirectory, "DemoData.json"));

app.UseExceptionHandler();
app.UseForwardedHeaders(new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedProto });
app.UseRouting();
app.UseLocalWorkspace();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.MapProjectAuthentication(accounts);
MicrosoftSignIn.Map(app, microsoftSignIn);
app.MapWorkspace(store, accounts);
// Reconcile schedule-driven statuses immediately and every minute while the API is running.
app.Lifetime.ApplicationStarted.Register(() => _ = Task.Run(async () =>
{
    using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
    var stopping = app.Lifetime.ApplicationStopping;
    try
    {
        do
        {
            try { store.AdvanceScheduledMilestones(); }
            catch (Exception error) { app.Logger.LogError(error, "Milestone schedule reconciliation failed."); }
        } while (await timer.WaitForNextTickAsync(stopping));
    }
    catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
}));
app.MapWorkspaceUsers(accounts, new RolePolicies(database));
app.Run();
