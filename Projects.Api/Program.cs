using Projects.Api.Endpoints;
using Projects.Api.Middleware;
using Projects.Api.Workspaces;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 128 * 1024);
builder.Services.AddProblemDetails();

var app = builder.Build();
var store = new WorkspaceStore();
if (builder.Configuration.GetValue("Projects:UseSampleData", true))
    store.SeedDemo(Path.Combine(AppContext.BaseDirectory, "DemoData.json"));

app.UseExceptionHandler();
app.UseLocalWorkspace();
app.MapWorkspace(store);
app.Run();
