using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;

namespace Projects.Api.Authentication;

internal sealed class MicrosoftSignIn(Guid tenantId, Guid clientId, string clientSecret,
    Uri publicOrigin, IReadOnlyDictionary<Guid, string> accountLinks)
{
    private const string Scheme = "MicrosoftEntra";
    private const string StartPath = "/api/auth/microsoft";
    private const string CallbackPath = StartPath + "/callback";
    private const string FailurePath = "/?microsoftSignIn=failed";
    private Uri StartUri => new(publicOrigin, StartPath);

    public static MicrosoftSignIn? ReadConfiguration(IConfiguration configuration)
    {
        var settings = configuration.GetSection("MicrosoftSignIn");
        var secret = settings["ClientSecret"];
        if (!Guid.TryParse(settings["TenantId"], out var tenant) || tenant == Guid.Empty ||
            !Guid.TryParse(settings["ClientId"], out var client) || client == Guid.Empty ||
            string.IsNullOrWhiteSpace(secret) ||
            !Uri.TryCreate(settings["PublicOrigin"], UriKind.Absolute, out var origin) ||
            origin.Scheme != Uri.UriSchemeHttps || origin.PathAndQuery != "/" ||
            origin.Fragment.Length != 0 || origin.UserInfo.Length != 0)
            return null;

        var links = new Dictionary<Guid, string>();
        foreach (var link in settings.GetSection("AccountLinks").GetChildren())
        {
            if (Guid.TryParse(link.Key, out var objectId) && objectId != Guid.Empty &&
                !string.IsNullOrWhiteSpace(link.Value))
                links.Add(objectId, link.Value.Trim());
        }
        return links.Count == 0 ? null : new MicrosoftSignIn(tenant, client, secret, origin, links);
    }

    public void AddAuthentication(AuthenticationBuilder authentication)
    {
        authentication.AddOpenIdConnect(Scheme, options =>
        {
            options.Authority = $"https://login.microsoftonline.com/{tenantId:D}/v2.0";
            options.ClientId = clientId.ToString("D");
            options.ClientSecret = clientSecret;
            options.SignInScheme = CookieAuthenticationDefaults.AuthenticationScheme;
            options.CallbackPath = CallbackPath;
            options.ResponseType = "code";
            options.UsePkce = true;
            options.MapInboundClaims = false;
            options.SaveTokens = false;
            options.Scope.Clear();
            options.Scope.Add("openid");
            options.Scope.Add("profile");
            options.Events.OnRedirectToIdentityProvider = context =>
            {
                context.ProtocolMessage.RedirectUri = new Uri(publicOrigin, CallbackPath).AbsoluteUri;
                return Task.CompletedTask;
            };
            options.Events.OnTokenValidated = ValidateAccount;
            options.Events.OnRemoteFailure = context =>
            {
                context.HandleResponse();
                context.Response.Redirect(FailurePath);
                return Task.CompletedTask;
            };
        });
    }

    private async Task ValidateAccount(TokenValidatedContext context)
    {
        if (!Guid.TryParse(context.Principal?.FindFirstValue("tid"), out var tenant) || tenant != tenantId ||
            !Guid.TryParse(context.Principal?.FindFirstValue("oid"), out var objectId) ||
            !accountLinks.TryGetValue(objectId, out var userId))
        {
            context.Fail("A linked Projects account is required.");
            return;
        }

        var accounts = context.HttpContext.RequestServices.GetRequiredService<WorkspaceAccounts>();
        var account = await accounts.FindByIdAsync(userId, context.HttpContext.RequestAborted);
        if (account is null || string.IsNullOrWhiteSpace(account.PasswordHash))
        {
            context.Fail("A linked Projects account is required.");
            return;
        }
        context.Principal = ProjectAuthentication.CreatePrincipal(account);
    }

    public static void Map(WebApplication app, MicrosoftSignIn? microsoft)
    {
        app.MapGet("/api/auth/providers", () => Results.Ok(new { microsoft = microsoft?.StartUri.AbsoluteUri }));
        app.MapGet(StartPath, (HttpContext context) =>
        {
            if (microsoft is null || !context.Request.IsHttps) return Results.Redirect(FailurePath);
            return Results.Challenge(new AuthenticationProperties { RedirectUri = "/" }, [Scheme]);
        });
    }
}
