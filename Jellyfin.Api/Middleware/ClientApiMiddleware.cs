using System;
using System.Threading.Tasks;
using Jellyfin.Api.Constants;
using Jellyfin.Api.Extensions;
using Jellyfin.Api.OAuth;
using Microsoft.Extensions.DependencyInjection;
using MediaBrowser.Controller.Configuration;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Api.Middleware;

/// <summary>
/// Restricts every listener except the explicitly configured private port to client operations.
/// </summary>
public sealed class ClientApiMiddleware(RequestDelegate next, int adminPort)
{
    /// <summary>Checks the authenticated principal and selected route before dispatch or a WebSocket upgrade.</summary>
    /// <param name="context">The incoming request.</param>
    /// <param name="configuration">Server setup state.</param>
    /// <returns>The request task.</returns>
    public Task Invoke(HttpContext context, IServerConfigurationManager configuration)
    {
        // Use the accepted socket. Host and forwarded headers are supplied by clients or proxies.
        if (context.Connection.LocalPort == adminPort)
        {
            context.Features.Set(new PrivateListener());
            return AuthorizeAsync(context, true);
        }

        var action = context.GetEndpoint()?.Metadata.GetMetadata<ClientApiAttribute>();
        var socket = context.WebSockets.IsWebSocketRequest
            && (context.Request.Path.Equals("/socket", StringComparison.OrdinalIgnoreCase)
                || context.Request.Path.Equals("/websocket", StringComparison.OrdinalIgnoreCase));
        if ((!socket && action is null)
            || (!configuration.Configuration.IsStartupWizardCompleted && action?.AllowDuringSetup != true))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        }

        // The authentication handler assigns this role to both API keys and administrator devices.
        if (context.User.IsInRole(UserRoles.Administrator))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        }

        if (action is not null)
        {
            context.Features.Set(action);
        }

        return AuthorizeAsync(context, false);
    }

    private async Task AuthorizeAsync(HttpContext context, bool admin)
    {
        if (context.RequestServices.GetService<OAuthOptions>() is { SsoOnly: true })
        {
            var route = context.GetEndpoint()?.Metadata.GetMetadata<Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor>();
            // The web client queries this capability on every user menu mount.
            if (route?.ControllerName == "QuickConnect" && route.MethodInfo.Name == "GetQuickConnectEnabled")
            {
                await context.Response.WriteAsJsonAsync(false, context.RequestAborted).ConfigureAwait(false);
                return;
            }

            if (route?.ControllerName is "QuickConnect" or "Startup"
                || (route?.ControllerName == "User" && route.MethodInfo.Name is
                    "AuthenticateUser" or "AuthenticateUserByName" or "AuthenticateWithQuickConnect"
                    or "ForgotPassword" or "ForgotPasswordPin" or "UpdateUserPassword" or "UpdateUserPasswordLegacy" or "GetPublicUsers"))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            if (context.User.Identity?.IsAuthenticated == true && !context.User.GetIsApiKey()
                && context.RequestServices.GetRequiredService<OAuthService>().Find(context.User.GetToken(), context.User.GetUserId(), admin) == null)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
        }

        if (context.User.Identity?.IsAuthenticated == true && !context.User.GetIsApiKey()
            && context.RequestServices.GetService<OAuthOptions>() is { AuthZen: true } options)
        {
            var id = context.User.GetUserId();
            var recovery = admin && id != Guid.Empty && id == options.RecoveryUserId && context.User.IsInRole(UserRoles.Administrator);
            var action = HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method) ? "read" : "write";
            if (!recovery && !await context.RequestServices.GetRequiredService<OAuthService>()
                .AllowedAsync(id, admin, action, context.RequestAborted).ConfigureAwait(false))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
        }

        await next(context).ConfigureAwait(false);
    }
}
