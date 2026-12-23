using System;
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Api.OAuth;

/// <summary>Settings for the single trusted authorization server.</summary>
public sealed class OAuthOptions
{
    /// <summary>Gets or sets a value indicating whether federated login is available.</summary>
    public bool Enabled { get; set; }

    public bool SsoOnly { get; set; }
    public Guid WorkerSubject { get; set; }

    public string SessionDirectory { get; set; } = "/config/oidc-sessions";

    /// <summary>Gets or sets the public Jellyfin resource identifier, including the base path.</summary>
    public string Resource { get; set; } = string.Empty;

    /// <summary>Gets or sets the exact issuer identifier.</summary>
    public string Issuer { get; set; } = string.Empty;

    /// <summary>Gets or sets the confidential client ID.</summary>
    public string ClientId { get; set; } = string.Empty;

    /// <summary>Gets or sets the confidential client's secret.</summary>
    public string ClientSecret { get; set; } = string.Empty;

    /// <summary>Gets or sets the scope for acquiring introspection credentials.</summary>
    public string ServerScope { get; set; } = "introspection";

    /// <summary>Gets or sets the user scopes. Including openid requires signed ID tokens.</summary>
    public string Scope { get; set; } = "openid jellyfin";

    /// <summary>Gets or sets the public clients, keyed by platform.</summary>
    public Dictionary<string, string> Clients { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Gets or sets explicit subject bindings. Subjects are case sensitive.</summary>
    public OAuthUser[] Users { get; set; } = [];

    /// <summary>Gets or sets a value indicating whether to use client_secret_basic at introspection.</summary>
    public bool BasicIntrospection { get; set; }

    /// <summary>Gets or sets a value indicating whether browsers automatically start sign-in.</summary>
    public bool AutoLogin { get; set; }

    /// <summary>Gets or sets the private resource identifier.</summary>
    public string AdminResource { get; set; } = string.Empty;

    /// <summary>Gets or sets the independent private web client.</summary>
    public string AdminClient { get; set; } = string.Empty;

    /// <summary>Gets or sets the required viewer group.</summary>
    public string ViewerGroup { get; set; } = string.Empty;

    /// <summary>Gets or sets the required administrator group.</summary>
    public string AdminGroup { get; set; } = string.Empty;

    /// <summary>Gets or sets separate administrator identities keyed by issuer subject.</summary>
    public OAuthUser[] AdminUsers { get; set; } = [];

    /// <summary>Gets or sets a value indicating whether to require Keycloak AuthZEN decisions.</summary>
    public bool AuthZen { get; set; }

    /// <summary>Gets or sets the private recovery operator excluded from external policy.</summary>
    public Guid RecoveryUserId { get; set; }

    /// <summary>Gets the required scopes.</summary>
    public string[] Scopes => Scope.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Reject incomplete or unsafe enabled configurations.</summary>
    public void Validate()
    {
        if (!Enabled)
        {
            return;
        }

        if (!IsIdentifier(Resource) || Resource.EndsWith('/') || !IsIdentifier(Issuer)
            || string.IsNullOrWhiteSpace(ClientId) || string.IsNullOrWhiteSpace(ClientSecret)
            || Clients.Count == 0 || Clients.Values.Any(string.IsNullOrWhiteSpace) || Clients.ContainsValue(ClientId)
            || Clients.Keys.Any(key => key is not ("web" or "desktop" or "ios" or "android" or "androidtv" or "desktoptv"))
            || Clients.Values.Distinct(StringComparer.Ordinal).Count() != Clients.Count
            || Users.Any(u => string.IsNullOrEmpty(u.Subject) || u.UserId.Equals(Guid.Empty))
            || Users.Select(u => u.Subject).Distinct(StringComparer.Ordinal).Count() != Users.Length
            || ((AdminResource.Length > 0 || AdminClient.Length > 0 || AdminUsers.Length > 0)
                && (!IsIdentifier(AdminResource) || new Uri(AdminResource).AbsolutePath != "/" || AdminResource.EndsWith('/')
                    || AdminResource == Resource || string.IsNullOrWhiteSpace(AdminClient) || Clients.ContainsValue(AdminClient)
                    || AdminClient == ClientId || string.IsNullOrWhiteSpace(AdminGroup) || !Scopes.Contains("openid")
                    || AdminUsers.Any(u => string.IsNullOrWhiteSpace(u.Subject) || u.UserId == Guid.Empty || u.UserId == RecoveryUserId)
                    || AdminUsers.Select(u => u.UserId).Distinct().Count() != AdminUsers.Length
                    || AdminUsers.Select(u => u.Subject).Distinct(StringComparer.Ordinal).Count() != AdminUsers.Length))
            || Scopes.Length == 0)
        {
            throw new InvalidOperationException("Invalid OAuth configuration. Check HTTPS identifiers, client credentials, platform registrations, scopes and user bindings.");
        }
    }

    private static bool IsIdentifier(string value)
        => Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.IsWellFormedOriginalString()
            && uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0;
}
