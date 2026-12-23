using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Jellyfin.Api.OAuth;

public sealed partial class OAuthService
{
    public sealed record Link(string Issuer, string Client, string Subject, string Sid, Guid User, string? Hint);
    private sealed class Registry
    {
        public Dictionary<string, Link> Links { get; set; } = new();
        public Dictionary<string, Guid> Operators { get; set; } = new();
        public Dictionary<string, long> Barriers { get; set; } = new();
        public Dictionary<string, long> Seen { get; set; } = new();
    }

    private readonly object _gate = new();
    private Registry? _registry;
    private IDataProtector? _protector;

    private string StatePath => Path.Combine(options.SessionDirectory, "links.bin");

    private Registry Load()
    {
        if (_registry != null) return _registry;
        var directory = Directory.CreateDirectory(options.SessionDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        _protector = DataProtectionProvider.Create(directory).CreateProtector("Jellyfin.OIDC.Sessions.v1");
        return _registry = File.Exists(StatePath)
            ? JsonSerializer.Deserialize<Registry>(_protector.Unprotect(File.ReadAllBytes(StatePath))) ?? throw new InvalidDataException()
            : new Registry();
    }

    private void Save(Registry registry)
    {
        try
        {
            File.WriteAllBytes(StatePath + ".tmp", _protector!.Protect(JsonSerializer.SerializeToUtf8Bytes(registry)));
            File.Move(StatePath + ".tmp", StatePath, true);
        }
        catch
        {
            _registry = null;
            throw;
        }
    }

    public static string TokenHash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    public Link? Find(string? token, Guid user, bool admin)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        lock (_gate)
        {
            var link = Load().Links.GetValueOrDefault(TokenHash(token));
            return link != null && link.Issuer == options.Issuer && link.User == user
                && (admin ? link.Client == options.AdminClient : options.Clients.Values.Contains(link.Client)) ? link : null;
        }
    }

    public void Forget(string token)
    {
        lock (_gate)
        {
            var state = Load();
            if (state.Links.Remove(TokenHash(token))) Save(state);
        }
    }

    // Called only after validating the ID token, introspecting the grant and mapping the subject.
    internal bool Bind(string token, Guid user, string idToken, bool browser)
    {
        var jwt = new JsonWebToken(idToken);
        var client = jwt.Audiences.Single();
        var sid = jwt.GetPayloadValue<string>("sid");
        var issued = new DateTimeOffset(jwt.IssuedAt).ToUnixTimeSeconds();
        lock (_gate)
        {
            var state = Load();
            if (issued <= state.Barriers.GetValueOrDefault(client + ":" + sid)) return false;
            state.Links[TokenHash(token)] = new Link(jwt.Issuer, client, jwt.Subject, sid, user, browser ? idToken : null);
            Save(state);
            return true;
        }
    }

    public async Task<HashSet<string>?> RevokeAsync(string logoutToken, CancellationToken ct)
    {
        const string evt = "http://schemas.openid.net/event/backchannel-logout";
        if (!_handler.CanReadToken(logoutToken)) return null;
        var raw = new JsonWebToken(logoutToken);
        if (raw.Issuer != options.Issuer || raw.Audiences.Count() != 1 || raw.Alg != SecurityAlgorithms.RsaSha256
            || !options.Clients.Values.Append(options.AdminClient).Contains(raw.Audiences.Single())
            || raw.TryGetPayloadValue<JsonElement>("nonce", out _) || raw.Claims.Any(c => c.Type == "nonce")
            || !raw.TryGetPayloadValue<string>("sid", out var sid) || string.IsNullOrWhiteSpace(sid)
            || string.IsNullOrWhiteSpace(raw.Id) || raw.IssuedAt < DateTime.UtcNow.AddMinutes(-5)
            || raw.IssuedAt > DateTime.UtcNow.AddSeconds(30)) return null;
        using var payload = JsonDocument.Parse(Base64UrlEncoder.DecodeBytes(raw.EncodedPayload));
        var claims = payload.RootElement;
        if (claims.TryGetProperty("nonce", out _) || !claims.TryGetProperty("events", out var events)
            || events.ValueKind != JsonValueKind.Object || !events.TryGetProperty(evt, out var data)
            || data.ValueKind != JsonValueKind.Object || data.EnumerateObject().Any()) return null;
        using var http = factory.CreateClient(nameof(OAuthService));
        var metadata = await DiscoverAsync(http, ct).ConfigureAwait(false);
        if (Field(metadata, "issuer") != options.Issuer) return null;
        var keys = new JsonWebKeySet(await http.GetStringAsync(Endpoint(metadata, "jwks_uri"), ct).ConfigureAwait(false));
        var result = await _handler.ValidateTokenAsync(logoutToken, new TokenValidationParameters
        {
            ValidIssuer = options.Issuer,
            ValidAudiences = options.Clients.Values.Append(options.AdminClient),
            IgnoreTrailingSlashWhenValidatingAudience = false,
            ValidateIssuerSigningKey = true,
            IssuerSigningKeys = keys.GetSigningKeys(),
            ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
            RequireExpirationTime = false,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromSeconds(30)
        }).ConfigureAwait(false);
        if (!result.IsValid) return null;

        var client = raw.Audiences.Single();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var issued = new DateTimeOffset(raw.IssuedAt).ToUnixTimeSeconds();
        lock (_gate)
        {
            var state = Load();
            var key = client + ":" + raw.Id;
            if (state.Seen.ContainsKey(key)) return new();
            var matches = state.Links.Where(kv => kv.Value.Issuer == options.Issuer && kv.Value.Client == client
                && kv.Value.Sid == sid && (string.IsNullOrEmpty(raw.Subject) || raw.Subject == kv.Value.Subject)).Select(kv => kv.Key).ToHashSet();
            foreach (var match in matches) state.Links.Remove(match);
            state.Seen = state.Seen.Where(kv => kv.Value > now - 600).ToDictionary();
            state.Barriers = state.Barriers.Where(kv => kv.Value > now - 86400).ToDictionary();
            state.Seen[key] = now;
            var session = client + ":" + sid;
            state.Barriers[session] = Math.Max(issued, state.Barriers.GetValueOrDefault(session));
            Save(state);
            return matches;
        }
    }
}
