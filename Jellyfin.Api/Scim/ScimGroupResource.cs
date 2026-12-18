using System.Text.Json.Serialization;

namespace Jellyfin.Api.Scim;

/// <summary>Supported fields of a SCIM Group resource.</summary>
public sealed class ScimGroupResource
{
    /// <summary>Gets or sets the directory-generated identifier.</summary>
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    /// <summary>Gets or sets the provisioning client's immutable identifier.</summary>
    [JsonPropertyName("externalId")]
    public string? ExternalId { get; set; }

    /// <summary>Gets or sets the group name.</summary>
    [JsonPropertyName("displayName")]
    public string? DisplayName { get; set; }

    /// <summary>Gets or sets the complete set of direct users.</summary>
    [JsonPropertyName("members")]
    public ScimValue[]? Members { get; set; }
}
