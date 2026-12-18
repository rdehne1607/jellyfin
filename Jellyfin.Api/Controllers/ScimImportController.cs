using System;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Api.Scim;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Api.Controllers;

/// <summary>Administrator-only directory import.</summary>
[Authorize(Policy = Policies.RequiresElevation)]
[Route("SCIM")]
public sealed class ScimImportController(ScimOptions options, ScimProvisioner provisioner) : BaseJellyfinApiController
{
    /// <summary>Previews or imports users from the configured SCIM directory.</summary>
    /// <param name="cancellationToken">Request cancellation.</param>
    /// <param name="dryRun">Set to false to apply the changes.</param>
    /// <returns>Account counts and per-user results.</returns>
    [HttpPost("Import")]
    public async Task<ActionResult<ScimImportReport>> ImportScimUsers(CancellationToken cancellationToken, [FromQuery] bool dryRun = true)
    {
        Response.Headers.CacheControl = "no-store";
        if (!options.CanImport)
        {
            return NotFound();
        }

        try
        {
            return await provisioner.ImportAsync(dryRun, null, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException or FormatException)
        {
            return StatusCode(StatusCodes.Status502BadGateway, "SCIM directory authentication or listing failed.");
        }
    }
}
