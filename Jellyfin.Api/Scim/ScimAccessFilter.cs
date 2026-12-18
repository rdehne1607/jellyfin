using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using MediaBrowser.Controller.Configuration;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Api.Scim;

/// <summary>Authenticates the provisioning client separately from Jellyfin users and API keys.</summary>
public sealed class ScimAccessFilter(ScimOptions options, IServerConfigurationManager server, ScimProvisioner provisioner) : IAuthorizationFilter, IAsyncActionFilter
{
    /// <inheritdoc />
    public void OnAuthorization(AuthorizationFilterContext context)
    {
        var request = context.HttpContext.Request;
        var response = context.HttpContext.Response;
        response.Headers.CacheControl = "no-store";
        if (!options.CanProvision || !server.Configuration.IsStartupWizardCompleted)
        {
            context.Result = new NotFoundResult();
        }
        else if (!request.IsHttps)
        {
            context.Result = Error(403, "HTTPS is required.");
        }
        else if (!AuthenticationHeaderValue.TryParse(request.Headers.Authorization.ToString(), out var auth)
            || !auth.Scheme.Equals("Bearer", System.StringComparison.OrdinalIgnoreCase) || auth.Parameter is null
            || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(auth.Parameter), Encoding.UTF8.GetBytes(options.ProvisioningToken)))
        {
            response.Headers.WWWAuthenticate = "Bearer";
            context.Result = Error(401, "A valid provisioning token is required.");
        }
    }

    /// <inheritdoc />
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        // Serialize read-modify-write requests, including overlapping group and direct role changes.
        if (HttpMethods.IsGet(context.HttpContext.Request.Method))
        {
            await next().ConfigureAwait(false);
            return;
        }

        await provisioner.InboundWrites.WaitAsync(context.HttpContext.RequestAborted).ConfigureAwait(false);
        try
        {
            await next().ConfigureAwait(false);
        }
        finally
        {
            provisioner.InboundWrites.Release();
        }
    }

    internal static JsonResult Result(object data, int status = 200)
        => new(data) { StatusCode = status, ContentType = "application/scim+json" };

    internal static JsonResult Error(int status, string detail, string? scimType = null)
        => Result(
            new
            {
                schemas = new[] { "urn:ietf:params:scim:api:messages:2.0:Error" },
                status = status.ToString(CultureInfo.InvariantCulture),
                detail,
                scimType
            },
            status);
}
