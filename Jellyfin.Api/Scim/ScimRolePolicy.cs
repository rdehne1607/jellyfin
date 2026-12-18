using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;

namespace Jellyfin.Api.Scim;

internal static class ScimRolePolicy
{
    internal static void Validate(ScimOptions options)
    {
        var roles = new HashSet<string>(StringComparer.Ordinal);
        var permissions = Enum.GetNames<PermissionKind>().Where(n => n.StartsWith("Enable", StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);
        foreach (var rule in options.RoleMappings)
        {
            if (!ScimValue.IsValid(rule.Role) || !roles.Add(rule.Role)
                || rule.Permissions.Count == 0 || !rule.Permissions.Keys.All(permissions.Contains)
                || rule.DirectSources.Any(s => s is not ("inbound" or "directory")))
            {
                throw new InvalidOperationException("SCIM roles require unique names, valid direct sources and named Enable* permissions.");
            }
        }

        foreach (var rule in options.GroupMappings)
        {
            if (rule.Source is not ("directory" or "inbound") || !ScimValue.IsValid(rule.GroupId)
                || rule.Roles.Length == 0 || !rule.Roles.All(roles.Contains))
            {
                throw new InvalidOperationException("SCIM group mappings require a source, stable group ID and configured roles.");
            }
        }
    }

    internal static string[] DirectRoles(ScimIdentity identity)
        => JsonSerializer.Deserialize<string[]>(identity.RolesJson) ?? [];

    internal static void SetRoles(ScimIdentity identity, ScimValue[]? roles)
    {
        if (roles?.Any(r => !ScimValue.IsValid(r?.Value)) == true)
        {
            throw new ArgumentException("Invalid SCIM role.", nameof(roles));
        }

        identity.RolesJson = JsonSerializer.Serialize((roles ?? []).Select(r => r.Value).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray());
    }

    internal static bool Apply(ScimOptions options, ScimIdentity identity, bool deprovision = false)
    {
        var user = identity.User;
        if (user.HasPermission(PermissionKind.IsAdministrator))
        {
            return false;
        }

        var desired = new Dictionary<PermissionKind, bool>();
        if (!deprovision)
        {
            var source = identity.Directory == ScimProvisioner.Inbound ? "inbound" : "directory";
            var direct = DirectRoles(identity).ToHashSet(StringComparer.Ordinal);
            var inherited = new HashSet<string>(StringComparer.Ordinal);
            if (source == "inbound" || options.SyncGroups)
            {
                foreach (var mapping in options.GroupMappings)
                {
                    if (mapping.Source == source && identity.Groups.Any(g => g.Directory == identity.Directory && g.ExternalId == mapping.GroupId))
                    {
                        inherited.UnionWith(mapping.Roles);
                    }
                }
            }

            foreach (var role in options.RoleMappings)
            {
                if (inherited.Contains(role.Role) || (direct.Contains(role.Role) && role.DirectSources.Contains(source, StringComparer.Ordinal)))
                {
                    foreach (var (name, enabled) in role.Permissions)
                    {
                        var kind = Enum.Parse<PermissionKind>(name);
                        // A denial takes precedence, independent of assignment order.
                        desired[kind] = enabled && desired.GetValueOrDefault(kind, true);
                    }
                }
            }
        }

        var baseline = JsonSerializer.Deserialize<Dictionary<PermissionKind, bool>>(identity.PermissionBaselineJson)!;
        var changed = false;
        foreach (var (kind, value) in desired)
        {
            var current = user.HasPermission(kind);
            baseline.TryAdd(kind, current);
            changed |= current != value;
            user.SetPermission(kind, value);
        }

        foreach (var (kind, original) in baseline)
        {
            if (!desired.ContainsKey(kind))
            {
                changed |= user.HasPermission(kind) != original;
                user.SetPermission(kind, original);
                baseline.Remove(kind);
            }
        }

        identity.PermissionBaselineJson = JsonSerializer.Serialize(baseline);
        return changed;
    }
}
