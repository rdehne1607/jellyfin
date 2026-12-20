using System;
using System.Linq;
using System.Text.Json;

namespace Jellyfin.Api.Scim;

/// <summary>Validates and applies an ordered PATCH document to a detached resource.</summary>
public sealed record ScimPatch(ScimPatch.Operation[]? Operations)
{
    private static readonly JsonSerializerOptions _json = new() { PropertyNameCaseInsensitive = true };

    internal bool TryApply(ScimUser user) => TryApply((op, path, value) =>
    {
        if (TryValues(op, path, "roles", value, user.Roles, out var roles))
        {
            user.Roles = roles;
            return true;
        }

        if (op == "remove")
        {
            return false;
        }

        switch (path.ToLowerInvariant())
        {
            case "active" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                user.Active = value.GetBoolean();
                return true;
            case "active" when value.ValueKind == JsonValueKind.String && bool.TryParse(value.GetString(), out var active):
                user.Active = active;
                return true;
            // Keycloak sends these profile fields in the same patch as deactivation.
            // Jellyfin has no corresponding account fields. They cannot change bindings or roles.
            case "name.givenname" or "name.familyname" or "emails[primary eq true].value"
                when value.ValueKind == JsonValueKind.String:
                return true;
            case "username" when value.ValueKind == JsonValueKind.String:
                user.UserName = value.GetString();
                return true;
            case "externalid" when value.ValueKind == JsonValueKind.String:
                return user.ExternalId == value.GetString();
            default:
                return false;
        }
    });

    internal bool TryApply(ScimGroupResource group) => TryApply((op, path, value) =>
    {
        if (TryValues(op, path, "members", value, group.Members, out var members))
        {
            group.Members = members;
            return true;
        }

        if (op == "remove" || value.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        if (path.Equals("displayName", StringComparison.OrdinalIgnoreCase))
        {
            group.DisplayName = value.GetString();
            return true;
        }

        return path.Equals("externalId", StringComparison.OrdinalIgnoreCase) && value.GetString() == group.ExternalId;
    });

    internal static (string? Attribute, string? Value) Equality(string filter)
    {
        var parts = filter.Trim().Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 3 && parts[1].Equals("eq", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                return (parts[0].ToLowerInvariant(), JsonSerializer.Deserialize<string>(parts[2]));
            }
            catch (JsonException)
            {
                return default;
            }
        }

        return default;
    }

    private static bool TryValues(string op, string path, string name, JsonElement value, ScimValue[]? current, out ScimValue[]? result)
    {
        current ??= [];
        result = null;
        var members = name == "members";
        var comparer = members ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        if (op == "remove" && path.StartsWith(name + "[", StringComparison.OrdinalIgnoreCase) && path.EndsWith(']'))
        {
            var (attribute, target) = Equality(path[(name.Length + 1)..^1]);
            if (attribute != "value" || !ScimValue.IsValid(target))
            {
                return false;
            }

            result = current.Where(v => !comparer.Equals(v.Value, target)).ToArray();
            return true;
        }

        if (!path.Equals(name, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (op == "remove" && value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            result = [];
            return true;
        }

        if (value.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var values = value.Deserialize<ScimValue[]>(_json)!;
        if (values.Any(v => members ? !ScimValue.IsUser(v) : !ScimValue.IsValid(v?.Value)))
        {
            return false;
        }

        result = op switch
        {
            "add" => current.UnionBy(values, v => v.Value, comparer).ToArray(),
            "remove" => current.ExceptBy(values.Select(v => v.Value), v => v.Value, comparer).ToArray(),
            _ => values
        };
        return true;
    }

    private bool TryApply(Func<string, string, JsonElement, bool> assign)
    {
        if (Operations is not { Length: > 0 })
        {
            return false;
        }

        try
        {
            foreach (var operation in Operations)
            {
                var op = operation?.Op?.ToLowerInvariant();
                if (operation is null || op is not ("add" or "replace" or "remove"))
                {
                    return false;
                }

                if (operation.Path is null && op != "remove" && operation.Value.ValueKind == JsonValueKind.Object)
                {
                    foreach (var attribute in operation.Value.EnumerateObject())
                    {
                        if (!assign(op, attribute.Name, attribute.Value))
                        {
                            return false;
                        }
                    }
                }
                else if (operation.Path is null || !assign(op, operation.Path, operation.Value))
                {
                    return false;
                }
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>A single path or object update.</summary>
    public sealed record Operation(string? Op, string? Path, JsonElement Value);
}
