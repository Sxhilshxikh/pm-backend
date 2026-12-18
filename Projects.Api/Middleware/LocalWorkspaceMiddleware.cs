using System.Net;
using Projects.Api.Domain;

namespace Projects.Api.Middleware;

internal static class LocalWorkspaceMiddleware
{
    public static void UseLocalWorkspace(this WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            try
            {
                var request = context.Request;
                var remote = context.Connection.RemoteIpAddress;
                var host = request.Host.Host.ToLowerInvariant();
                if (remote is null || !IPAddress.IsLoopback(remote) ||
                    host is not ("127.0.0.1" or "localhost" or "[::1]" or "::1"))
                    throw new ApiFault(403, "Projects is available on this computer only.");
                if (!(HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)) &&
                    request.Headers["X-Projects-Request"] != "1")
                    throw new ApiFault(403, "The Projects request header is required.");
                await next(context);
            }
            catch (ApiFault error)
            {
                context.Response.StatusCode = error.StatusCode;
                await context.Response.WriteAsJsonAsync(new { message = error.Message });
            }
        });
    }
}
