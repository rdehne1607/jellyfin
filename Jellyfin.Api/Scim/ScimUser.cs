using System.Text.Json.Serialization;

namespace Jellyfin.Api.Scim;

/// <summary>Subset of the SCIM core User schema understood by Jellyfin.</summary>
public sealed class ScimUser
{
    /// <summary>Gets or sets the directory-generated identifier.</summary>
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    /// <summary>Gets or sets the identifier assigned by the provisioning client.</summary>
    [JsonPropertyName("externalId")]
    public string? ExternalId { get; set; }

    /// <summary>Gets or sets the account name.</summary>
    [JsonPropertyName("userName")]
    public string? UserName { get; set; }

    /// <summary>Gets or sets the administrative status, or null when unspecified.</summary>
    [JsonPropertyName("active")]
    public bool? Active { get; set; }

    /// <summary>Gets or sets direct role assignments.</summary>
    [JsonPropertyName("roles")]
    public ScimValue[]? Roles { get; set; }
}
