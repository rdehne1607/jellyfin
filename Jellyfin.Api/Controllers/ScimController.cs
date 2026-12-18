using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Api.Scim;
using Jellyfin.Data;
using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using static Jellyfin.Api.Scim.ScimAccessFilter;

namespace Jellyfin.Api.Controllers;

/// <summary>SCIM 2.0 User and Group provisioning, scoped to accounts created by the provisioning client.</summary>
[AllowAnonymous]
[TypeFilter<ScimAccessFilter>]
[Route("scim/v2")]
[RequestSizeLimit(65536)]
public sealed partial class ScimController(IDbContextFactory<JellyfinDbContext> factory, ScimProvisioner provisioner, ScimGroups groups) : BaseJellyfinApiController
{
    private const string UserSchema = "urn:ietf:params:scim:schemas:core:2.0:User";
    private const string GroupSchema = "urn:ietf:params:scim:schemas:core:2.0:Group";
    private const int MaxPageSize = 200;

    /// <summary>Describes supported provisioning capabilities.</summary>
    /// <returns>The SCIM provider configuration.</returns>
    [HttpGet("ServiceProviderConfig")]
    public IActionResult GetScimServiceProviderConfig() => Result(new
    {
        schemas = new[] { "urn:ietf:params:scim:schemas:core:2.0:ServiceProviderConfig" },
        patch = new { supported = true },
        bulk = new { supported = false, maxOperations = 0, maxPayloadSize = 0 },
        filter = new { supported = true, maxResults = MaxPageSize },
        changePassword = new { supported = false },
        sort = new { supported = false },
        etag = new { supported = false },
        authenticationSchemes = new[] { new { type = "oauthbearertoken", name = "Bearer", description = "Dedicated SCIM provisioning token" } }
    });

    /// <summary>Describes the supported resource types.</summary>
    /// <param name="id">Optional resource type identifier.</param>
    /// <returns>The User and Group resource types.</returns>
    [HttpGet("ResourceTypes")]
    [HttpGet("ResourceTypes/{id}")]
    public IActionResult GetScimResourceTypes([FromRoute] string? id = null)
    {
        const string Schema = "urn:ietf:params:scim:schemas:core:2.0:ResourceType";
        var resource = new { schemas = new[] { Schema }, id = "User", name = "User", endpoint = "/Users", schema = UserSchema };
        var group = new { schemas = new[] { Schema }, id = "Group", name = "Group", endpoint = "/Groups", schema = GroupSchema };
        return Describe(id, "User", resource, "Group", group);
    }

    /// <summary>Describes supported attributes of a SCIM User or Group.</summary>
    /// <param name="id">Optional schema identifier.</param>
    /// <returns>The core resource schemas.</returns>
    [HttpGet("Schemas")]
    [HttpGet("Schemas/{id}")]
    public IActionResult GetScimSchemas([FromRoute] string? id = null)
    {
        const string Schema = "urn:ietf:params:scim:schemas:core:2.0:Schema";
        static object Values(string name, string mutability) => new
        {
            name,
            type = "complex",
            multiValued = true,
            required = false,
            mutability,
            returned = "default",
            subAttributes = new[]
            {
                new { name = "value", type = "string", multiValued = false, required = true, caseExact = true, mutability, returned = "default" }
            }
        };

        var user = new
        {
            schemas = new[] { Schema },
            id = UserSchema,
            name = "User",
            attributes = new object[]
            {
                new { name = "userName", type = "string", multiValued = false, required = true, caseExact = false, mutability = "readWrite", returned = "default", uniqueness = "server" },
                new { name = "active", type = "boolean", multiValued = false, required = false, caseExact = false, mutability = "readWrite", returned = "default", uniqueness = "none" },
                Values("roles", "readWrite"),
                Values("groups", "readOnly")
            }
        };
        var group = new
        {
            schemas = new[] { Schema },
            id = GroupSchema,
            name = "Group",
            attributes = new object[]
            {
                new { name = "displayName", type = "string", multiValued = false, required = true, caseExact = false, mutability = "readWrite", returned = "default", uniqueness = "none" },
                Values("members", "readWrite")
            }
        };
        return Describe(id, UserSchema, user, GroupSchema, group);
    }

    /// <summary>Lists accounts managed through inbound provisioning.</summary>
    /// <param name="cancellationToken">Request cancellation.</param>
    /// <param name="filter">Equality on userName, externalId or id.</param>
    /// <param name="startIndex">One-based starting index.</param>
    /// <param name="count">Maximum records to return.</param>
    /// <returns>A SCIM ListResponse.</returns>
    [HttpGet("Users")]
    public async Task<IActionResult> ListScimUsers(CancellationToken cancellationToken, [FromQuery] string? filter = null, [FromQuery] int startIndex = 1, [FromQuery] int count = 100)
    {
        var db = await factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using (db.ConfigureAwait(false))
        {
            var query = InboundUsers(db);
            if (!string.IsNullOrWhiteSpace(filter))
            {
                query = ApplyFilter(query, filter);
                if (query is null)
                {
                    return Error(400, "Expected equality on userName, externalId or id.", "invalidFilter");
                }
            }

            startIndex = Math.Max(1, startIndex);
            count = Math.Clamp(count, 0, MaxPageSize);
            var total = await query.CountAsync(cancellationToken).ConfigureAwait(false);
            var page = await query.OrderBy(i => i.UserId).Skip(startIndex - 1).Take(count).ToListAsync(cancellationToken).ConfigureAwait(false);
            return Result(new
            {
                schemas = new[] { "urn:ietf:params:scim:api:messages:2.0:ListResponse" },
                totalResults = total,
                startIndex,
                itemsPerPage = page.Count,
                Resources = page.Select(Resource)
            });
        }
    }

    /// <summary>Gets a provisioned account.</summary>
    /// <param name="id">The SCIM resource identifier.</param>
    /// <param name="cancellationToken">Request cancellation.</param>
    /// <returns>The matching SCIM user.</returns>
    [HttpGet("Users/{id:guid}")]
    public async Task<IActionResult> GetScimUser(Guid id, CancellationToken cancellationToken)
    {
        var identity = await FindAsync(id, cancellationToken).ConfigureAwait(false);
        return identity is null ? Missing() : Result(Resource(identity));
    }

    /// <summary>Provisions a new Jellyfin user.</summary>
    /// <param name="input">The core User resource.</param>
    /// <param name="cancellationToken">Request cancellation.</param>
    /// <returns>The created resource.</returns>
    [HttpPost("Users")]
    public Task<IActionResult> CreateScimUser([FromBody] ScimUser input, CancellationToken cancellationToken)
        => SaveAsync(provisioner.NewIdentity(ScimProvisioner.Inbound, input.ExternalId, input.ExternalId), input, cancellationToken);

    /// <summary>Replaces a provisioned account's supported attributes.</summary>
    /// <param name="id">The SCIM resource identifier.</param>
    /// <param name="input">The replacement User resource.</param>
    /// <param name="cancellationToken">Request cancellation.</param>
    /// <returns>The modified resource.</returns>
    [HttpPut("Users/{id:guid}")]
    public async Task<IActionResult> ReplaceScimUser(Guid id, [FromBody] ScimUser input, CancellationToken cancellationToken)
    {
        var identity = await FindAsync(id, cancellationToken).ConfigureAwait(false);
        if (identity is null)
        {
            return Missing();
        }

        if (input.ExternalId is not null && input.ExternalId != identity.ExternalId)
        {
            return Error(400, "The externalId cannot be reassigned.", "mutability");
        }

        return await SaveAsync(identity, input, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Updates account attributes and direct roles.</summary>
    /// <param name="id">The SCIM resource identifier.</param>
    /// <param name="patch">The PatchOp document.</param>
    /// <param name="cancellationToken">Request cancellation.</param>
    /// <returns>The modified resource.</returns>
    [HttpPatch("Users/{id:guid}")]
    public async Task<IActionResult> PatchScimUser(Guid id, [FromBody] ScimPatch patch, CancellationToken cancellationToken)
    {
        var identity = await FindAsync(id, cancellationToken).ConfigureAwait(false);
        if (identity is null)
        {
            return Missing();
        }

        var input = new ScimUser
        {
            UserName = identity.User.Username,
            ExternalId = identity.ExternalId,
            Roles = ScimRolePolicy.DirectRoles(identity).Select(r => new ScimValue(r)).ToArray()
        };
        if (!patch.TryApply(input))
        {
            return Error(400, "Expected an update to userName, active or roles.", "invalidPath");
        }

        return await SaveAsync(identity, input, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Disables and unlinks the user while retaining local history.</summary>
    /// <param name="id">The SCIM resource identifier.</param>
    /// <param name="cancellationToken">Request cancellation.</param>
    /// <returns>No content when deprovisioned.</returns>
    [HttpDelete("Users/{id:guid}")]
    public async Task<IActionResult> DeleteScimUser(Guid id, CancellationToken cancellationToken)
    {
        var identity = await FindAsync(id, cancellationToken).ConfigureAwait(false);
        if (identity is null)
        {
            return Missing();
        }

        try
        {
            await provisioner.SaveAsync(identity, identity.User.Username, false, ScimOperation.Deprovision, cancellationToken).ConfigureAwait(false);
            return NoContent();
        }
        catch (UnauthorizedAccessException)
        {
            return Error(403, "Administrator accounts cannot be modified by SCIM.");
        }
        catch (ScimConflictException)
        {
            return Missing();
        }
    }

    private static JsonResult Describe(string? id, string userId, object user, string groupId, object group)
    {
        if (id is not null)
        {
            if (string.Equals(id, groupId, StringComparison.OrdinalIgnoreCase))
            {
                return Result(group);
            }

            return string.Equals(id, userId, StringComparison.OrdinalIgnoreCase) ? Result(user) : Error(404, "Unknown resource.");
        }

        return Result(new
        {
            schemas = new[] { "urn:ietf:params:scim:api:messages:2.0:ListResponse" },
            totalResults = 2,
            startIndex = 1,
            itemsPerPage = 2,
            Resources = new[] { user, group }
        });
    }

    private static JsonResult Missing() => Error(404, "SCIM user not found.");

    private static IQueryable<ScimIdentity> InboundUsers(JellyfinDbContext db)
        => db.ScimIdentities.AsNoTracking().AsSplitQuery().Include(i => i.Groups).Include(i => i.User).ThenInclude(u => u.Permissions)
            .Where(i => i.Directory == ScimProvisioner.Inbound);

    private static IQueryable<ScimIdentity>? ApplyFilter(IQueryable<ScimIdentity> query, string filter)
    {
        var (attribute, value) = ScimPatch.Equality(filter);
        if (value is null)
        {
            return null;
        }

        var normalized = value.ToUpperInvariant();
        return attribute switch
        {
            "username" => query.Where(i => i.User.NormalizedUsername == normalized),
            "externalid" => query.Where(i => i.ExternalId == value),
            "id" when Guid.TryParse(value, out var id) => query.Where(i => i.UserId.Equals(id)),
            _ => null
        };
    }

    private async Task<ScimIdentity?> FindAsync(Guid id, CancellationToken cancellationToken)
    {
        var db = await factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using (db.ConfigureAwait(false))
        {
            return await InboundUsers(db).SingleOrDefaultAsync(i => i.UserId.Equals(id), cancellationToken).ConfigureAwait(false);
        }
    }

    private string LocationFor(Guid id) => $"{Request.Scheme}://{Request.Host}{Request.PathBase}/scim/v2/Users/{id:D}";

    private object Resource(ScimIdentity identity) => new
    {
        schemas = new[] { UserSchema },
        id = identity.UserId.ToString("D"),
        externalId = identity.ExternalId,
        userName = identity.User.Username,
        active = !identity.User.HasPermission(PermissionKind.IsDisabled),
        roles = ScimRolePolicy.DirectRoles(identity).Select(value => new { value }),
        groups = identity.Groups.OrderBy(g => g.Id).Select(g => new { value = g.Id.ToString("D"), display = g.DisplayName, type = "direct" }),
        meta = new { resourceType = "User", location = LocationFor(identity.UserId) }
    };

    private async Task<IActionResult> SaveAsync(ScimIdentity identity, ScimUser input, CancellationToken cancellationToken)
    {
        var create = identity.UserId.Equals(Guid.Empty);
        try
        {
            ScimRolePolicy.SetRoles(identity, input.Roles);
            await provisioner.SaveAsync(identity, input.UserName, input.Active, ScimOperation.Apply, cancellationToken).ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException)
        {
            return Error(403, "Administrator accounts cannot be modified by SCIM.");
        }
        catch (ScimConflictException)
        {
            return Error(409, "Username or identifier is already assigned.", "uniqueness");
        }
        catch (DbUpdateException)
        {
            return Error(409, "Account update conflicted with an existing record.", "uniqueness");
        }
        catch (ArgumentException)
        {
            return Error(400, "Check the username, externalId and role values.", "invalidValue");
        }

        var saved = await FindAsync(identity.UserId, cancellationToken).ConfigureAwait(false);
        if (saved is null)
        {
            return Missing();
        }

        Response.Headers.Location = LocationFor(saved.UserId);
        return Result(Resource(saved), create ? 201 : 200);
    }
}
