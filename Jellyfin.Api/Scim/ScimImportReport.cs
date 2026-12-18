using System;
using System.Collections.Generic;

namespace Jellyfin.Api.Scim;

/// <summary>Results of a directory import or preview.</summary>
public sealed class ScimImportReport
{
    /// <summary>Gets a value indicating whether the operation was a preview.</summary>
    public bool DryRun { get; init; }

    /// <summary>Gets the number of new accounts.</summary>
    public int Created { get; internal set; }

    /// <summary>Gets the number of modified accounts.</summary>
    public int Updated { get; internal set; }

    /// <summary>Gets the number of unchanged accounts.</summary>
    public int Unchanged { get; internal set; }

    /// <summary>Gets the number of skipped invalid or conflicting records.</summary>
    public int Skipped => Results.Count - Created - Updated - Unchanged;

    /// <summary>Gets the number of new groups.</summary>
    public int GroupsCreated { get; internal set; }

    /// <summary>Gets the number of renamed groups or groups with changed membership.</summary>
    public int GroupsUpdated { get; internal set; }

    /// <summary>Gets the number of unchanged groups.</summary>
    public int GroupsUnchanged { get; internal set; }

    /// <summary>Gets the number of groups removed from the upstream snapshot.</summary>
    public int GroupsDeleted { get; internal set; }

    /// <summary>Gets the number of new memberships.</summary>
    public int MembershipsAdded { get; internal set; }

    /// <summary>Gets the number of removed memberships.</summary>
    public int MembershipsRemoved { get; internal set; }

    /// <summary>Gets the number of member references outside the successful user import.</summary>
    public int MembershipsSkipped { get; internal set; }

    /// <summary>Gets per-record results, including local identifiers for manual OAuth linking.</summary>
    public List<Entry> Results { get; } = [];

    /// <summary>Result of a single directory record.</summary>
    public sealed record Entry(string? DirectoryId, Guid? UserId, string Status);
}
