using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Api.Extensions;
using Jellyfin.Api.OAuth;
using Jellyfin.Data.Queries;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Session;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Api.Controllers;

[Route("Users/OAuth")]
public sealed class OidcLogoutController(OAuthOptions options, OAuthService oauth, IDeviceManager devices, ISessionManager sessions) : BaseJellyfinApiController
{
    private bool Admin => HttpContext.Features.Get<PrivateListener>() != null;

    [ClientApi, Authorize, HttpPost("Session")]
    public IActionResult Check()
    {
        Response.Headers.CacheControl = "no-store";
        if (!options.SsoOnly) return NotFound();
        if (oauth.Find(User.GetToken(), User.GetUserId(), Admin) is null) return Unauthorized();
        return NoContent();
    }

    [ClientApi, Authorize, HttpPost("Logout")]
    public IActionResult Begin()
    {
        Response.Headers.CacheControl = "no-store";
        var origin = Admin ? options.AdminResource : options.Resource;
        if (!options.SsoOnly || !string.Equals(Request.Headers.Origin.ToString(), origin, StringComparison.Ordinal)) return BadRequest();
        var link = oauth.Find(User.GetToken(), User.GetUserId(), Admin);
        if (link?.Hint is null) return Unauthorized();
        return new JsonResult(new
        {
            endpoint = options.Issuer + "/protocol/openid-connect/logout",
            fields = new { client_id = link.Client, id_token_hint = link.Hint, post_logout_redirect_uri = origin + "/web/" }
        });
    }

    [AllowAnonymous, HttpPost("/scim/v2/oidc-logout"), RequestSizeLimit(32768)]
    public async Task<IActionResult> Backchannel([FromForm(Name = "logout_token")] string token, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        if (!Admin || !options.SsoOnly || !options.Enabled) return NotFound();
        try
        {
            var matches = await oauth.RevokeAsync(token, ct).ConfigureAwait(false);
            if (matches == null) return BadRequest();
            if (matches.Count != 0)
            {
                foreach (var device in devices.GetDevices(new DeviceQuery()).Items)
                {
                    if (matches.Contains(OAuthService.TokenHash(device.AccessToken)))
                        await sessions.Logout(device).ConfigureAwait(false);
                }
            }

            return Ok();
        }
        catch (Exception ex) when (ex is ArgumentException or System.Text.Json.JsonException or FormatException or Microsoft.IdentityModel.Tokens.SecurityTokenException)
        {
            return BadRequest();
        }
    }
}
