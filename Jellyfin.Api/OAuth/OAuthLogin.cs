using System.ComponentModel.DataAnnotations;

namespace Jellyfin.Api.OAuth;

/// <summary>Public client details for a new Jellyfin device session.</summary>
public sealed class OAuthLogin
{
    /// <summary>Gets or sets the application name.</summary>
    [Required]
    [MaxLength(256)]
    public string App { get; set; } = string.Empty;

    /// <summary>Gets or sets the application version.</summary>
    [Required]
    [MaxLength(128)]
    public string AppVersion { get; set; } = string.Empty;

    /// <summary>Gets or sets the device identifier.</summary>
    [Required]
    [MaxLength(512)]
    public string DeviceId { get; set; } = string.Empty;

    /// <summary>Gets or sets the device name.</summary>
    [Required]
    [MaxLength(256)]
    public string DeviceName { get; set; } = string.Empty;

    /// <summary>Gets or sets the client platform.</summary>
    [Required]
    public string Platform { get; set; } = string.Empty;

    /// <summary>Gets or sets the signed OpenID Connect ID token.</summary>
    public string? IdToken { get; set; }

    /// <summary>Gets or sets the nonce from the initiating user agent.</summary>
    public string? Nonce { get; set; }
}
