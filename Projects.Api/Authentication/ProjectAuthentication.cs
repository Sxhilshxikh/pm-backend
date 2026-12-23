
using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Projects.Api.Domain;

namespace Projects.Api.Authentication;

internal static class ProjectAuthentication
{
    private const string PasswordVersion = "projects-password-version";
    private const string LoginLimit = "projects-login";

    public static void AddProjectAuthentication(this IServiceCollection services, MicrosoftSignIn? microsoft)
    {
        services.AddDataProtection();
        var authentication = services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(options =>
            {
                options.Cookie.Name = "Amnikon.Projects.Session";
                options.Cookie.HttpOnly = true;
                options.Cookie.SameSite = SameSiteMode.Strict;
                options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
                options.ExpireTimeSpan = TimeSpan.FromHours(8);
                options.SlidingExpiration = false;
                options.Events.OnRedirectToLogin = context => Respond(context.HttpContext,
                    StatusCodes.Status401Unauthorized, "Sign in to continue.");
                options.Events.OnRedirectToAccessDenied = context => Respond(context.HttpContext,
                    StatusCodes.Status403Forbidden, "You do not have access.");
                options.Events.OnValidatePrincipal = ValidateSession;
            });
        microsoft?.AddAuthentication(authentication);
        services.AddAuthorization();
        services.AddRateLimiter(options =>
        {
            options.AddPolicy(LoginLimit, context => RateLimitPartition.GetFixedWindowLimiter(
                context.Connection.RemoteIpAddress?.ToString() ?? "local",
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 10,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0
                }));
            options.OnRejected = (context, _) => new ValueTask(Respond(context.HttpContext,
                StatusCodes.Status429TooManyRequests, "Too many attempts. Wait a minute and try again."));
        });
    }

    public static void MapProjectAuthentication(this WebApplication app, WorkspaceAccounts accounts)
    {
        app.MapPost("/api/auth/login", async (LoginRequest input, HttpContext context) =>
        {
            var email = input.Email?.Trim();
            if (string.IsNullOrEmpty(email) || email.Length > 254 ||
                string.IsNullOrEmpty(input.Password) || input.Password.Length > 1024)
                throw new ApiFault(401, "Email or password is incorrect.");

            var account = await accounts.VerifyAsync(email, input.Password, context.RequestAborted);
            if (account is null)
                throw new ApiFault(401, "Email or password is incorrect.");

            await context.SignInAsync(CreatePrincipal(account));
            return Results.NoContent();
        }).RequireRateLimiting(LoginLimit);

        app.MapPost("/api/auth/logout", async (HttpContext context) =>
        {
            await context.SignOutAsync();
            return Results.NoContent();
        }).RequireAuthorization();
    }

    internal static ClaimsPrincipal CreatePrincipal(WorkspaceAccount account)
    {
        var user = account.WorkspaceUser;
        var identity = new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, user.Id), new Claim(ClaimTypes.Name, user.Name),
             new Claim(ClaimTypes.Email, user.Email), new Claim(PasswordVersion, account.SessionVersion)],
            CookieAuthenticationDefaults.AuthenticationScheme);
        return new ClaimsPrincipal(identity);
    }

    public static ProjectUser CurrentActor(HttpContext context)
    {
        var account = context.Items[typeof(WorkspaceAccount)] as WorkspaceAccount
            ?? throw new ApiFault(401, "Sign in to continue.");
        return account.WorkspaceUser;
    }

    private static async Task ValidateSession(CookieValidatePrincipalContext context)
    {
        var principal = context.Principal;
        var accounts = context.HttpContext.RequestServices.GetRequiredService<WorkspaceAccounts>();
        var actorId = principal?.FindFirstValue(ClaimTypes.NameIdentifier);
        var account = actorId is null ? null :
            await accounts.FindByIdAsync(actorId, context.HttpContext.RequestAborted);
        if (account is null || string.IsNullOrWhiteSpace(account.PasswordHash) ||
            !string.Equals(principal?.FindFirstValue(ClaimTypes.Email), account.WorkspaceUser.Email, StringComparison.OrdinalIgnoreCase) ||
            principal?.FindFirstValue(PasswordVersion) != account.SessionVersion)
        {
            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync();
            return;
        }
        context.HttpContext.Items[typeof(WorkspaceAccount)] = account;
    }

    private static Task Respond(HttpContext context, int status, string message)
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(new { message });
    }

    internal sealed record LoginRequest(string? Email, string? Password);
}
