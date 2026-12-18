using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;

namespace Jellyfin.Database.Implementations.Entities;

/// <summary>A group owned by a single SCIM source.</summary>
[Index(nameof(Directory), nameof(ExternalId), IsUnique = true)]
public sealed class ScimGroup
{
    /// <summary>Gets or sets the local group identifier.</summary>
    public Guid Id { get; set; }

    /// <summary>Gets or sets the provisioning source.</summary>
    [MaxLength(512)]
    public required string Directory { get; set; }

    /// <summary>Gets or sets the upstream ID or inbound externalId.</summary>
    [MaxLength(512)]
    public string? ExternalId { get; set; }

    /// <summary>Gets or sets the group name.</summary>
    [MaxLength(512)]
    public required string DisplayName { get; set; }

    /// <summary>Gets or sets the group name for case-insensitive searches.</summary>
    [MaxLength(512)]
    public required string NormalizedName { get; set; }

    /// <summary>Gets the direct members.</summary>
    [JsonIgnore]
    public ICollection<ScimIdentity> Members { get; } = new HashSet<ScimIdentity>();
}
