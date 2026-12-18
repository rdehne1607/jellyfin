using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;

namespace Jellyfin.Database.Implementations.Entities;

/// <summary>Stable ownership of a directory-provisioned account.</summary>
[Index(nameof(Directory), nameof(ExternalId), IsUnique = true)]
[Index(nameof(Issuer), nameof(Subject), IsUnique = true)]
public sealed class ScimIdentity
{
    /// <summary>Gets or sets the local account identifier.</summary>
    [Key]
    public Guid UserId { get; set; }

    /// <summary>Gets or sets the account. Never serialize its credentials.</summary>
    [JsonIgnore]
    public User User { get; set; } = null!;

    /// <summary>Gets or sets the directory which owns this mapping.</summary>
    [MaxLength(512)]
    public required string Directory { get; set; }

    /// <summary>Gets or sets the stable, case-sensitive identifier in the directory.</summary>
    [MaxLength(512)]
    public string? ExternalId { get; set; }

    /// <summary>Gets or sets the issuer explicitly trusted at provisioning time.</summary>
    [MaxLength(512)]
    public string? Issuer { get; set; }

    /// <summary>Gets or sets the immutable login subject, if explicitly enabled.</summary>
    [MaxLength(512)]
    public string? Subject { get; set; }

    /// <summary>Gets or sets a value indicating whether the directory disabled this account.</summary>
    public bool DisabledByScim { get; set; }

    /// <summary>Gets or sets the direct role values as a JSON array.</summary>
    public string RolesJson { get; set; } = "[]";

    /// <summary>Gets or sets the original local permissions while controlled by SCIM.</summary>
    public string PermissionBaselineJson { get; set; } = "{}";

    /// <summary>Gets direct group memberships.</summary>
    [JsonIgnore]
    public ICollection<ScimGroup> Groups { get; } = new HashSet<ScimGroup>();
}
