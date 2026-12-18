using System;

namespace Jellyfin.Api.OAuth;

/// <summary>Links an issuer subject to an existing Jellyfin account.</summary>
public sealed class OAuthUser
{
    /// <summary>Gets or sets the exact subject.</summary>
    public string Subject { get; set; } = string.Empty;

    /// <summary>Gets or sets the Jellyfin account identifier.</summary>
    public Guid UserId { get; set; }
}
