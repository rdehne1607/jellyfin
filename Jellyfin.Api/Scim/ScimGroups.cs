using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Library;
using Microsoft.EntityFrameworkCore;

namespace Jellyfin.Api.Scim;

/// <summary>Reconciles direct membership and the resulting permissions in one database transaction.</summary>
public sealed class ScimGroups(ScimOptions options, IUserManager users)
{
    internal static ScimGroup Create(string source, string? externalId, string name)
        => new()
        {
            Directory = source,
            ExternalId = externalId,
            DisplayName = name,
            NormalizedName = name.ToUpperInvariant()
        };

    internal async Task SyncAsync(JellyfinDbContext db, List<ScimGroupResource> snapshot, ScimImportReport report, CancellationToken cancellationToken)
    {
        var stored = await db.ScimGroups.Include(g => g.Members).Where(g => g.Directory == options.DirectoryUrl)
            .ToDictionaryAsync(g => g.ExternalId!, StringComparer.Ordinal, cancellationToken).ConfigureAwait(false);
        var eligible = report.Results.Where(r => r.Status is "Created" or "Updated" or "Unchanged")
            .ToDictionary(r => r.DirectoryId!, r => r.UserId, StringComparer.Ordinal);
        var changes = new Dictionary<ScimGroup, HashSet<Guid>?>();
        foreach (var resource in snapshot)
        {
            var create = !stored.Remove(resource.Id!, out var group);
            group ??= Create(options.DirectoryUrl, resource.Id, resource.DisplayName!);
            var old = group.Members.Select(i => i.ExternalId!).ToHashSet(StringComparer.Ordinal);
            var desired = (resource.Members ?? []).Select(m => m.Value).ToHashSet(StringComparer.Ordinal);
            report.MembershipsSkipped += desired.RemoveWhere(id => !eligible.ContainsKey(id));
            report.MembershipsAdded += desired.Count(id => !old.Contains(id));
            report.MembershipsRemoved += old.Count(id => !desired.Contains(id));

            if (create)
            {
                report.GroupsCreated++;
                db.ScimGroups.Add(group);
            }
            else if (group.DisplayName != resource.DisplayName || !old.SetEquals(desired))
            {
                report.GroupsUpdated++;
                group.DisplayName = resource.DisplayName!;
                group.NormalizedName = group.DisplayName.ToUpperInvariant();
            }
            else
            {
                report.GroupsUnchanged++;
                continue;
            }

            if (!report.DryRun)
            {
                changes.Add(group, desired.Select(id => eligible[id]!.Value).ToHashSet());
            }
        }

        foreach (var group in stored.Values)
        {
            report.GroupsDeleted++;
            report.MembershipsRemoved += group.Members.Count;
            changes.Add(group, null);
        }

        if (!report.DryRun && changes.Count > 0)
        {
            await SaveAsync(db, options.DirectoryUrl, changes, cancellationToken).ConfigureAwait(false);
        }
    }

    internal async Task SaveAsync(JellyfinDbContext db, string source, Dictionary<ScimGroup, HashSet<Guid>?> changes, CancellationToken cancellationToken)
    {
        // Load all affected users and their other memberships before applying any assignments.
        var ids = changes.Keys.SelectMany(g => g.Members).Select(m => m.UserId).ToHashSet();
        foreach (var desired in changes.Values)
        {
            if (desired is not null)
            {
                ids.UnionWith(desired);
            }
        }

        var affected = new Dictionary<Guid, ScimIdentity>();
        foreach (var batch in ids.Chunk(500))
        {
            var identities = await db.ScimIdentities.AsSplitQuery().Include(i => i.Groups).Include(i => i.User).ThenInclude(u => u.Permissions)
                .Where(i => i.Directory == source && batch.Contains(i.UserId)).ToListAsync(cancellationToken).ConfigureAwait(false);
            foreach (var identity in identities)
            {
                affected.Add(identity.UserId, identity);
            }
        }

        if (affected.Count != ids.Count)
        {
            throw new ArgumentException("Unknown SCIM member.", nameof(changes));
        }

        foreach (var (group, desired) in changes)
        {
            foreach (var member in group.Members.Where(i => desired?.Contains(i.UserId) != true).ToArray())
            {
                member.Groups.Remove(group);
            }

            if (desired is null)
            {
                db.ScimGroups.Remove(group);
                continue;
            }

            foreach (var id in desired)
            {
                var member = affected[id];
                if (member.User.HasPermission(PermissionKind.IsAdministrator) && !member.Groups.Contains(group))
                {
                    throw new UnauthorizedAccessException("SCIM cannot assign administrators.");
                }

                member.Groups.Add(group);
            }
        }

        var modified = affected.Values.Where(i => ScimRolePolicy.Apply(options, i)).Select(i => i.UserId).ToArray();
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        foreach (var id in modified)
        {
            await users.NotifyScimPermissionsChangedAsync(id).ConfigureAwait(false);
        }
    }
}
