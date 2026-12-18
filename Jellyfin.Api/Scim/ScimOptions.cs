using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Api.OAuth;

namespace Jellyfin.Api.Scim;

/// <summary>Opt-in SCIM directory import and inbound provisioning settings.</summary>
public sealed class ScimOptions
{
    /// <summary>Gets or sets a value indicating whether SCIM is enabled.</summary>
    public bool Enabled { get; set; }

    /// <summary>Gets or sets the HTTPS base URL of the upstream SCIM directory.</summary>
    public string DirectoryUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets a read-only credential for the upstream directory.</summary>
    public string DirectoryToken { get; set; } = string.Empty;

    /// <summary>Gets or sets the scope for directory access with OAuth client credentials.</summary>
    public string DirectoryScope { get; set; } = string.Empty;

    /// <summary>Gets or sets an optional server-side SCIM filter.</summary>
    public string Filter { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether to reconcile the upstream Groups collection.</summary>
    public bool SyncGroups { get; set; }

    /// <summary>Gets or sets the list of permission sets that SCIM may manage.</summary>
    public RoleMapping[] RoleMappings { get; set; } = [];

    /// <summary>Gets or sets the source-specific group assignments.</summary>
    public GroupMapping[] GroupMappings { get; set; } = [];

    /// <summary>Gets or sets the requested number of records per page.</summary>
    public int PageSize { get; set; } = 100;

    /// <summary>Gets or sets the separate bearer secret authorizing inbound provisioning.</summary>
    public string ProvisioningToken { get; set; } = string.Empty;

    /// <summary>Gets or sets the explicitly trusted issuer for automatic subject bindings.</summary>
    public string OAuthIssuer { get; set; } = string.Empty;

    /// <summary>Gets or sets the upstream field containing the OAuth subject.</summary>
    public string SubjectAttribute { get; set; } = "id";

    /// <summary>Gets a value indicating whether directory imports are configured.</summary>
    public bool CanImport => Enabled && !string.IsNullOrWhiteSpace(DirectoryUrl);

    /// <summary>Gets a value indicating whether inbound provisioning is configured.</summary>
    public bool CanProvision => Enabled && !string.IsNullOrWhiteSpace(ProvisioningToken);

    /// <summary>Validates the configured sources and ensures their credentials are independent.</summary>
    /// <param name="oauth">The server OAuth settings.</param>
    public void Validate(OAuthOptions oauth)
    {
        if (!Enabled)
        {
            return;
        }

        DirectoryUrl = DirectoryUrl.TrimEnd('/');
        if ((!CanImport && !CanProvision)
            || (CanImport && (!Uri.TryCreate(DirectoryUrl, UriKind.Absolute, out var uri)
                || !uri.IsWellFormedOriginalString() || uri.Scheme != Uri.UriSchemeHttps
                || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0
                || DirectoryUrl.Length > 512 || PageSize is < 1 or > 1000
                || (string.IsNullOrWhiteSpace(DirectoryToken) && (!oauth.Enabled || string.IsNullOrWhiteSpace(DirectoryScope)))
                || (!string.IsNullOrEmpty(DirectoryToken) && !string.IsNullOrEmpty(DirectoryScope))))
            || (CanProvision && (ProvisioningToken.Length < 32 || ProvisioningToken.Any(char.IsWhiteSpace)
                || ProvisioningToken == DirectoryToken || ProvisioningToken == oauth.ClientSecret))
            || (OAuthIssuer.Length > 0 && (!oauth.Enabled || OAuthIssuer != oauth.Issuer || OAuthIssuer.Length > 512))
            || SubjectAttribute is not ("id" or "externalId"))
        {
            throw new InvalidOperationException("Invalid SCIM configuration. Check the HTTPS directory, page size, independent credentials and trusted issuer.");
        }

        ScimRolePolicy.Validate(this);
    }

    /// <summary>A named permission set with optional direct assignment from User.roles.</summary>
    public sealed class RoleMapping
    {
        /// <summary>Gets or sets the exact role value.</summary>
        public string Role { get; set; } = string.Empty;

        /// <summary>Gets or sets the permission names and desired values.</summary>
        public Dictionary<string, bool> Permissions { get; set; } = new(StringComparer.Ordinal);

        /// <summary>Gets or sets sources trusted to assign this role directly.</summary>
        public string[] DirectSources { get; set; } = [];
    }

    /// <summary>Maps a stable group identifier in one source to configured roles.</summary>
    public sealed class GroupMapping
    {
        /// <summary>Gets or sets the source, directory or inbound.</summary>
        public string Source { get; set; } = string.Empty;

        /// <summary>Gets or sets the directory ID or inbound externalId.</summary>
        public string GroupId { get; set; } = string.Empty;

        /// <summary>Gets or sets the roles assigned to group members.</summary>
        public string[] Roles { get; set; } = [];
    }
}
