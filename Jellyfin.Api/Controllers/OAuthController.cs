using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Api.OAuth;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Authentication;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.IdentityModel.Tokens;

namespace Jellyfin.Api.Controllers;

/// <summary>Discovery and exchange of provider grants for Jellyfin sessions.</summary>
[AllowAnonymous]
[Tags("Authentication")]
public sealed class OAuthController(
    OAuthOptions options,
    OAuthService oauth,
    IUserManager users,
    ISessionManager sessions,
    INetworkManager network) : BaseJellyfinApiController
{
    private bool Admin => options.AdminResource.Length > 0 && HttpContext.Features.Get<PrivateListener>() is not null;

    /// <summary>Returns RFC 9728 protected resource metadata.</summary>
    /// <returns>The public metadata when enabled.</returns>
    [ClientApi]
    [HttpGet("/.well-known/oauth-protected-resource")]
    public IActionResult GetProtectedResourceMetadata()
    {
        if (!options.Enabled)
        {
            return NotFound();
        }

        return new JsonResult(new
        {
            resource = Admin ? options.AdminResource : options.Resource,
            authorization_servers = new[] { options.Issuer },
            scopes_supported = options.Scopes,
            bearer_methods_supported = new[] { "header" },
            jellyfin_auto_login = options.AutoLogin,
            jellyfin_client_ids = Admin ? new Dictionary<string, string> { ["web"] = options.AdminClient } : options.Clients
        });
    }

    /// <summary>Exchanges a user access token for a normal Jellyfin device session.</summary>
    /// <param name="login">The client and optional ID token.</param>
    /// <param name="cancellationToken">Request cancellation.</param>
    /// <returns>The authenticated Jellyfin session.</returns>
    [ClientApi]
    [HttpPost("/Users/AuthenticateWithOAuth")]
    [RequestSizeLimit(65536)]
    public async Task<ActionResult<AuthenticationResult>> AuthenticateWithOAuth([FromBody] OAuthLogin login, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        if (!options.Enabled)
        {
            return NotFound();
        }

        if (!AuthenticationHeaderValue.TryParse(Request.Headers.Authorization.ToString(), out var header)
            || !header.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(header.Parameter))
        {
            return ChallengeBearer();
        }

        Guid? id;
        try
        {
            id = await oauth.AuthenticateAsync(login, header.Parameter, cancellationToken, Admin).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or FormatException or InvalidOperationException or ArgumentException or SecurityTokenException)
        {
            // Provider errors and validation exceptions may contain tokens. Never return or log their contents.
            return StatusCode(StatusCodes.Status502BadGateway);
        }

        var user = id.HasValue ? users.GetUserById(id.Value) : null;
        var remote = HttpContext.GetNormalizedRemoteIP().ToString();
        if (user is null || (options.AdminResource.Length > 0 && user.HasPermission(PermissionKind.IsAdministrator) != Admin) || user.HasPermission(PermissionKind.IsDisabled)
            || (!user.HasPermission(PermissionKind.EnableRemoteAccess) && !network.IsInLocalNetwork(remote))
            || !user.IsParentalScheduleAllowed())
        {
            return ChallengeBearer();
        }

        if (options.AuthZen && !await oauth.AllowedAsync(user.Id, Admin, "login", cancellationToken).ConfigureAwait(false))
        {
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        var result = await sessions.AuthenticateDirect(new AuthenticationRequest
        {
            ClientOnly = HttpContext.Features.Get<ClientApiAttribute>() is not null,
            UserId = user.Id,
            Username = user.Username,
            App = login.App,
            AppVersion = login.AppVersion,
            DeviceName = login.DeviceName,
            DeviceId = login.DeviceId,
            RemoteEndPoint = remote
        }).ConfigureAwait(false);
        if (options.SsoOnly && !oauth.Bind(result.AccessToken, user.Id, login.IdToken!, login.Platform == "web"))
        {
            await sessions.Logout(result.AccessToken).ConfigureAwait(false);
            return ChallengeBearer();
        }

        return result;
    }

    private UnauthorizedResult ChallengeBearer()
    {
        var resource = new Uri(Admin ? options.AdminResource : options.Resource);
        var path = resource.AbsolutePath == "/" ? string.Empty : resource.AbsolutePath;
        Response.Headers.WWWAuthenticate = $"Bearer resource_metadata=\"{resource.GetLeftPart(UriPartial.Authority)}/.well-known/oauth-protected-resource{path}\"";
        return Unauthorized();
    }
}
