using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Api.Scim;
using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using static Jellyfin.Api.Scim.ScimAccessFilter;

namespace Jellyfin.Api.Controllers;

public sealed partial class ScimController
{
    /// <summary>Lists groups managed by the inbound provisioning client.</summary>
    /// <param name="cancellationToken">Request cancellation.</param>
    /// <param name="filter">Equality on displayName, externalId or id.</param>
    /// <param name="startIndex">One-based starting index.</param>
    /// <param name="count">Maximum records to return.</param>
    /// <returns>A SCIM ListResponse.</returns>
    [HttpGet("Groups")]
    public async Task<IActionResult> ListScimGroups(CancellationToken cancellationToken, [FromQuery] string? filter = null, [FromQuery] int startIndex = 1, [FromQuery] int count = 100)
    {
        var db = await factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using (db.ConfigureAwait(false))
        {
            var query = InboundGroups(db).AsNoTracking();
            if (!string.IsNullOrWhiteSpace(filter))
            {
                var (attribute, value) = ScimPatch.Equality(filter);
                switch (attribute)
                {
                    case "displayname" when value is not null:
                        var normalized = value.ToUpperInvariant();
                        query = query.Where(g => g.NormalizedName == normalized);
                        break;
                    case "externalid" when value is not null:
                        query = query.Where(g => g.ExternalId == value);
                        break;
                    case "id" when Guid.TryParse(value, out var id):
                        query = query.Where(g => g.Id.Equals(id));
                        break;
                    default:
                        return Error(400, "Expected equality on displayName, externalId or id.", "invalidFilter");
                }
            }

            startIndex = Math.Max(1, startIndex);
            count = Math.Clamp(count, 0, MaxPageSize);
            var total = await query.CountAsync(cancellationToken).ConfigureAwait(false);
            var page = await query.OrderBy(g => g.Id).Skip(startIndex - 1).Take(count).ToListAsync(cancellationToken).ConfigureAwait(false);
            return Result(new
            {
                schemas = new[] { "urn:ietf:params:scim:api:messages:2.0:ListResponse" },
                totalResults = total,
                startIndex,
                itemsPerPage = page.Count,
                Resources = page.Select(GroupResource)
            });
        }
    }

    /// <summary>Gets a provisioned group and its members.</summary>
    /// <param name="id">The SCIM group identifier.</param>
    /// <param name="cancellationToken">Request cancellation.</param>
    /// <returns>The Group resource.</returns>
    [HttpGet("Groups/{id:guid}")]
    public async Task<IActionResult> GetScimGroup(Guid id, CancellationToken cancellationToken)
    {
        var db = await factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using (db.ConfigureAwait(false))
        {
            var group = await InboundGroups(db).AsNoTracking().SingleOrDefaultAsync(g => g.Id.Equals(id), cancellationToken).ConfigureAwait(false);
            return group is null ? Error(404, "SCIM group not found.") : Result(GroupResource(group));
        }
    }

    /// <summary>Creates a group with optional initial members.</summary>
    /// <param name="input">The Group resource.</param>
    /// <param name="cancellationToken">Request cancellation.</param>
    /// <returns>The created group.</returns>
    [HttpPost("Groups")]
    [RequestSizeLimit(8388608)]
    public Task<IActionResult> CreateScimGroup([FromBody] ScimGroupResource input, CancellationToken cancellationToken)
        => WriteGroupAsync(null, input, null, cancellationToken);

    /// <summary>Replaces a group's name and direct members.</summary>
    /// <param name="id">The SCIM group identifier.</param>
    /// <param name="input">The replacement Group resource.</param>
    /// <param name="cancellationToken">Request cancellation.</param>
    /// <returns>The modified group.</returns>
    [HttpPut("Groups/{id:guid}")]
    [RequestSizeLimit(8388608)]
    public Task<IActionResult> ReplaceScimGroup(Guid id, [FromBody] ScimGroupResource input, CancellationToken cancellationToken)
        => WriteGroupAsync(id, input, null, cancellationToken);

    /// <summary>Applies ordered membership and name changes.</summary>
    /// <param name="id">The SCIM group identifier.</param>
    /// <param name="patch">The PatchOp document.</param>
    /// <param name="cancellationToken">Request cancellation.</param>
    /// <returns>The modified group.</returns>
    [HttpPatch("Groups/{id:guid}")]
    [RequestSizeLimit(8388608)]
    public Task<IActionResult> PatchScimGroup(Guid id, [FromBody] ScimPatch patch, CancellationToken cancellationToken)
        => WriteGroupAsync(id, null, patch, cancellationToken);

    /// <summary>Deletes a group and removes its role assignments.</summary>
    /// <param name="id">The SCIM group identifier.</param>
    /// <param name="cancellationToken">Request cancellation.</param>
    /// <returns>No content on success.</returns>
    [HttpDelete("Groups/{id:guid}")]
    public Task<IActionResult> DeleteScimGroup(Guid id, CancellationToken cancellationToken)
        => WriteGroupAsync(id, null, null, cancellationToken);

    private static IQueryable<ScimGroup> InboundGroups(JellyfinDbContext db)
        => db.ScimGroups.Include(g => g.Members).Where(g => g.Directory == ScimProvisioner.Inbound);

    private static IEnumerable<object> GroupMembers(ScimGroup group)
        => group.Members.OrderBy(i => i.UserId).Select(i => new { value = i.UserId.ToString("D"), type = "User" });

    private string GroupLocation(Guid id) => $"{Request.Scheme}://{Request.Host}{Request.PathBase}/scim/v2/Groups/{id:D}";

    private object GroupResource(ScimGroup group) => new
    {
        schemas = new[] { GroupSchema },
        id = group.Id.ToString("D"),
        externalId = group.ExternalId,
        displayName = group.DisplayName,
        members = GroupMembers(group),
        meta = new { resourceType = "Group", location = GroupLocation(group.Id) }
    };

    private async Task<IActionResult> WriteGroupAsync(Guid? id, ScimGroupResource? input, ScimPatch? patch, CancellationToken cancellationToken)
    {
        var db = await factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using (db.ConfigureAwait(false))
        {
            ScimGroup group;
            if (id.HasValue)
            {
                var existing = await InboundGroups(db).SingleOrDefaultAsync(g => g.Id.Equals(id.Value), cancellationToken).ConfigureAwait(false);
                if (existing is null)
                {
                    return Error(404, "SCIM group not found.");
                }

                group = existing;
                if (patch is not null)
                {
                    input = new ScimGroupResource
                    {
                        DisplayName = group.DisplayName,
                        ExternalId = group.ExternalId,
                        Members = group.Members.Select(i => new ScimValue(i.UserId.ToString("D"), "User")).ToArray()
                    };
                    if (!patch.TryApply(input))
                    {
                        return Error(400, "Expected a displayName or members update.", "invalidPath");
                    }
                }

                if (input?.ExternalId is not null && input.ExternalId != group.ExternalId)
                {
                    return Error(400, "The externalId cannot be reassigned.", "mutability");
                }
            }
            else
            {
                group = ScimGroups.Create(ScimProvisioner.Inbound, input!.ExternalId, input.DisplayName ?? string.Empty);
                db.ScimGroups.Add(group);
            }

            HashSet<Guid>? desired = null;
            if (input is not null)
            {
                if (!ScimValue.IsValid(input.DisplayName) || (input.ExternalId is not null && !ScimValue.IsValid(input.ExternalId)))
                {
                    return Error(400, "Check the displayName and externalId.", "invalidValue");
                }

                group.DisplayName = input.DisplayName!;
                group.NormalizedName = group.DisplayName.ToUpperInvariant();
                desired = [];
                foreach (var member in input.Members ?? [])
                {
                    if (!ScimValue.IsUser(member) || !Guid.TryParse(member.Value, out var userId))
                    {
                        return Error(400, "Only direct User references are supported.", "invalidValue");
                    }

                    desired.Add(userId);
                }
            }

            try
            {
                await groups.SaveAsync(db, ScimProvisioner.Inbound, new() { [group] = desired }, cancellationToken).ConfigureAwait(false);
            }
            catch (ArgumentException)
            {
                return Error(400, "All members must be provisioned by this source.", "invalidValue");
            }
            catch (UnauthorizedAccessException)
            {
                return Error(403, "Administrator accounts cannot be assigned by SCIM.");
            }
            catch (DbUpdateException)
            {
                return Error(409, "Group update conflicts with an existing record.", "uniqueness");
            }

            if (input is null)
            {
                return NoContent();
            }

            Response.Headers.Location = GroupLocation(group.Id);
            return Result(GroupResource(group), id.HasValue ? 200 : 201);
        }
    }
}
