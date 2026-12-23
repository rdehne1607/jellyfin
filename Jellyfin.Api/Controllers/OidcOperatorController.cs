using MediaBrowser.Controller.Devices;
using Jellyfin.Data.Queries;
using System.Collections.Generic;
using System;
using System.Linq;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Api.OAuth;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Api.Controllers;

/// <summary>Private machine endpoint. The worker cannot adopt users or request Jellyfin tokens.</summary>
[Route("Users/OAuth/Operators")]
public sealed class OidcOperatorController(OAuthService oauth, IUserManager users, IDeviceManager devices, ISessionManager sessions) : BaseJellyfinApiController
{
    private static readonly SemaphoreSlim Writer = new(1);
    public sealed record Operation(string Action, Guid Subject = default, string? Login = null, Guid Id = default);

    [HttpPost, AllowAnonymous, RequestSizeLimit(4096)]
    public async Task<IActionResult> Manage([FromBody] Operation op, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        if (HttpContext.Features.Get<PrivateListener>() == null) return NotFound();
        if (!AuthenticationHeaderValue.TryParse(Request.Headers.Authorization, out var header)
            || !string.Equals(header.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(header.Parameter) || !await oauth.IsOperatorWorkerAsync(header.Parameter, ct).ConfigureAwait(false))
            return Unauthorized();

        await Writer.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var operators = oauth.Operators();
            if (op.Action == "check")
            {
                var active = operators.Values.Select(users.GetUserById)
                    .Where(u => u != null && u.HasPermission(PermissionKind.IsAdministrator) && !u.HasPermission(PermissionKind.IsDisabled))
                    .ToDictionary(u => u!.Id.ToString("N"), u => u!.Username);
                return new JsonResult(new { playing = sessions.Sessions.Count(s => s.NowPlayingItem != null), operators = active });
            }

            if (op.Subject == Guid.Empty || op.Action is not ("grant" or "revoke")
                || op.Login == null || !Regex.IsMatch(op.Login, @"\A[a-z0-9_][a-z0-9_.-]{0,48}-admin-[a-f0-9]{8}\z"))
                return BadRequest();

            var subject = op.Subject.ToString("D");
            var grant = op.Action == "grant";
            var known = operators.GetValueOrDefault(subject);
            if (known == Guid.Empty && !grant && op.Id != Guid.Empty)
                return new JsonResult(new { id = op.Id.ToString("N"), enabled = false });
            if (known == Guid.Empty)
            {
                if (!grant || op.Id != Guid.Empty || users.GetUserByName(op.Login) != null) return Conflict();
                var created = await users.CreateUserAsync(op.Login).ConfigureAwait(false);
                known = created.Id;
                oauth.SetOperator(subject, known);
            }

            var user = users.GetUserById(known);
            if (user == null || user.Username != op.Login || (known != op.Id && (!grant || op.Id != Guid.Empty))) return Conflict();
            user.SetPermission(PermissionKind.IsHidden, true);
            user.SetPermission(PermissionKind.IsAdministrator, grant);
            user.SetPermission(PermissionKind.IsDisabled, !grant);
            await users.UpdateUserAsync(user).ConfigureAwait(false);
            if (!grant)
            {
                oauth.SetOperator(subject, Guid.Empty);
                foreach (var session in devices.GetDevices(new DeviceQuery { UserId = known }).Items)
                    await sessions.Logout(session).ConfigureAwait(false);
            }

            return new JsonResult(new { id = known.ToString("N"), enabled = grant });
        }
        finally
        {
            Writer.Release();
        }
    }
}
