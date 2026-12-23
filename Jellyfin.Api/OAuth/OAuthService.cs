using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Api.Scim;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Jellyfin.Api.OAuth;

/// <summary>Validates a user grant against the configured issuer before creating a local session.</summary>
public sealed partial class OAuthService(OAuthOptions options, IHttpClientFactory factory, ScimSubjectResolver? scim = null)
{
    private readonly JsonWebTokenHandler _handler = new() { MapInboundClaims = false };

    /// <summary>Returns a bound account only for active, correctly scoped user grants.</summary>
    /// <param name="login">The initiating client and ID token.</param>
    /// <param name="token">The user access token.</param>
    /// <param name="cancellationToken">Request cancellation.</param>
    /// <param name="admin">Whether the request arrived at the dedicated private listener.</param>
    /// <returns>The mapped account identifier, or null for invalid credentials.</returns>
    public async Task<Guid?> AuthenticateAsync(OAuthLogin login, string token, CancellationToken cancellationToken, bool admin = false)
    {
        if (!options.Enabled || !options.Clients.TryGetValue(login.Platform, out var clientId) || string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        if (admin)
        {
            if (login.Platform != "web" || options.AdminClient.Length == 0)
            {
                return null;
            }

            clientId = options.AdminClient;
        }

        var oidc = options.Scopes.Contains("openid", StringComparer.Ordinal);
        var device = login.Platform is "androidtv" or "desktoptv";
        if ((options.SsoOnly && !oidc) || oidc && (string.IsNullOrEmpty(login.IdToken) || (!device && string.IsNullOrEmpty(login.Nonce))))
        {
            return null;
        }

        using var http = factory.CreateClient(nameof(OAuthService));
        var metadata = await DiscoverAsync(http, cancellationToken).ConfigureAwait(false);
        if (Field(metadata, "issuer") != options.Issuer)
        {
            return null;
        }

        AuthenticationHeaderValue authorization;
        if (options.BasicIntrospection)
        {
            var credentials = WebUtility.UrlEncode(options.ClientId) + ":" + WebUtility.UrlEncode(options.ClientSecret);
            authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials)));
        }
        else
        {
            var bearer = await GetMachineTokenAsync(http, metadata, options.ServerScope, cancellationToken).ConfigureAwait(false);
            if (bearer is null)
            {
                return null;
            }

            authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }

        var introspection = await PostAsync(
            http,
            Endpoint(metadata, "introspection_endpoint"),
            authorization,
            new Dictionary<string, string> { ["token"] = token, ["token_type_hint"] = "access_token" },
            cancellationToken).ConfigureAwait(false);

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (!introspection.TryGetProperty("active", out var active) || active.ValueKind != JsonValueKind.True
            || Field(introspection, "client_id") != clientId
            || (introspection.TryGetProperty("iss", out _) && Field(introspection, "iss") != options.Issuer)
            || (introspection.TryGetProperty("token_type", out _) && !string.Equals(Field(introspection, "token_type"), "Bearer", StringComparison.OrdinalIgnoreCase))
            || !introspection.TryGetProperty("exp", out var exp) || exp.GetInt64() <= now
            || (introspection.TryGetProperty("nbf", out var nbf) && nbf.GetInt64() > now)
            || !introspection.TryGetProperty("aud", out var aud) || !HasAudience(aud, admin ? options.AdminResource : options.Resource)
            || !options.Scopes.All((Field(introspection, "scope") ?? string.Empty).Split(' ').Contains))
        {
            return null;
        }

        var subject = Field(introspection, "sub");
        if (string.IsNullOrEmpty(subject))
        {
            return null;
        }

        var group = admin ? options.AdminGroup : options.ViewerGroup;
        if (group.Length != 0 && (!introspection.TryGetProperty("jellyfin_groups", out var groups)
            || groups.ValueKind != JsonValueKind.Array || !HasAudience(groups, group)))
        {
            return null;
        }

        Guid? userId = admin ? (Operators().TryGetValue(subject, out var op) ? op : null) : options.Users.SingleOrDefault(u => u.Subject == subject)?.UserId;
        if (!admin && !userId.HasValue && scim is not null)
        {
            userId = await scim.ResolveAsync(options.Issuer, subject, cancellationToken).ConfigureAwait(false);
        }

        if (userId is null || !oidc)
        {
            return userId;
        }

        using var keysResponse = await http.GetAsync(Endpoint(metadata, "jwks_uri"), cancellationToken).ConfigureAwait(false);
        var keys = new JsonWebKeySet(await keysResponse.EnsureSuccessStatusCode().Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
        var result = await _handler.ValidateTokenAsync(login.IdToken, new TokenValidationParameters
        {
            ValidIssuer = options.Issuer,
            ValidAudience = clientId,
            IgnoreTrailingSlashWhenValidatingAudience = false,
            ValidateIssuerSigningKey = true,
            IssuerSigningKeys = keys.GetSigningKeys(),
            ValidAlgorithms = [SecurityAlgorithms.RsaSha256, SecurityAlgorithms.EcdsaSha256],
            ClockSkew = TimeSpan.FromSeconds(30)
        }).ConfigureAwait(false);

        if (!result.IsValid || result.SecurityToken is not JsonWebToken jwt || jwt.Subject != subject
            || jwt.IssuedAt == DateTime.MinValue || jwt.IssuedAt > DateTime.UtcNow.AddSeconds(30)
            || jwt.Audiences.Count() != 1
            || (options.SsoOnly && (!jwt.TryGetPayloadValue<string>("sid", out var sid) || string.IsNullOrWhiteSpace(sid)
                || (Field(introspection, "sid") is string grantSid && grantSid != sid)))
            || (jwt.TryGetPayloadValue<string>("azp", out var party) && party != clientId)
            || (!device && (!jwt.TryGetPayloadValue<string>("nonce", out var nonce) || nonce != login.Nonce)))
        {
            return null;
        }

        if (jwt.TryGetPayloadValue<string>("at_hash", out var hash)
            && hash != Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(token)), 0, 16))
        {
            return null;
        }

        return userId;
    }

    internal async Task<string> GetDirectoryTokenAsync(string scope, CancellationToken cancellationToken)
    {
        using var http = factory.CreateClient(nameof(OAuthService));
        var metadata = await DiscoverAsync(http, cancellationToken).ConfigureAwait(false);
        if (!options.Enabled || Field(metadata, "issuer") != options.Issuer)
        {
            throw new JsonException("Invalid directory authorization server.");
        }

        return await GetMachineTokenAsync(http, metadata, scope, cancellationToken).ConfigureAwait(false)
            ?? throw new JsonException("Directory authorization failed.");
    }

    private async Task<string?> GetMachineTokenAsync(HttpClient http, JsonElement metadata, string scope, CancellationToken cancellationToken)
    {
        var credentials = WebUtility.UrlEncode(options.ClientId) + ":" + WebUtility.UrlEncode(options.ClientSecret);
        var form = new Dictionary<string, string> { ["grant_type"] = "client_credentials" };
        if (!string.IsNullOrEmpty(scope))
        {
            form["scope"] = scope;
        }

        var machine = await PostAsync(http, Endpoint(metadata, "token_endpoint"), new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials))), form, cancellationToken).ConfigureAwait(false);
        var bearer = Field(machine, "access_token");
        if (string.IsNullOrEmpty(bearer) || !string.Equals(Field(machine, "token_type"), "Bearer", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return bearer;
    }

    private async Task<JsonElement> DiscoverAsync(HttpClient http, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(new Uri(options.Issuer.TrimEnd('/') + "/.well-known/openid-configuration"), cancellationToken).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.NotFound)
        {
            return await ReadAsync(response, cancellationToken).ConfigureAwait(false);
        }

        var issuer = new Uri(options.Issuer);
        var url = issuer.GetLeftPart(UriPartial.Authority) + "/.well-known/oauth-authorization-server" + (issuer.AbsolutePath == "/" ? string.Empty : issuer.AbsolutePath);
        using var fallback = await http.GetAsync(new Uri(url), cancellationToken).ConfigureAwait(false);
        return await ReadAsync(fallback, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<JsonElement> PostAsync(HttpClient http, Uri endpoint, AuthenticationHeaderValue auth, Dictionary<string, string> form, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Authorization = auth;
        request.Content = new FormUrlEncodedContent(form);
        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        return await ReadAsync(response, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var body = await response.EnsureSuccessStatusCode().Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize<JsonElement>(body);
    }

    private static string? Field(JsonElement value, string key)
        => value.TryGetProperty(key, out var item) ? item.GetString() : null;

    private Uri Endpoint(JsonElement metadata, string field)
        => Uri.TryCreate(Field(metadata, field), UriKind.Absolute, out var uri)
            && uri.GetLeftPart(UriPartial.Authority) == new Uri(options.Issuer).GetLeftPart(UriPartial.Authority) && uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0
            ? uri : throw new JsonException("Invalid provider metadata.");

    private static bool HasAudience(JsonElement audience, string expected)
        => audience.ValueKind == JsonValueKind.Array ? audience.EnumerateArray().Any(item => item.GetString() == expected) : audience.GetString() == expected;
}
