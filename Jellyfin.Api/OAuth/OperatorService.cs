using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Api.OAuth;

public sealed partial class OAuthService
{
    internal async Task<bool> IsOperatorWorkerAsync(string token, CancellationToken ct)
    {
        if (!options.Enabled || !options.SsoOnly || !options.BasicIntrospection || options.WorkerSubject == Guid.Empty)
            return false;
        using var http = factory.CreateClient(nameof(OAuthService));
        var metadata = await DiscoverAsync(http, ct).ConfigureAwait(false);
        if (Field(metadata, "issuer") != options.Issuer) return false;
        var credentials = WebUtility.UrlEncode(options.ClientId) + ":" + WebUtility.UrlEncode(options.ClientSecret);
        var result = await PostAsync(http, Endpoint(metadata, "introspection_endpoint"),
            new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials))),
            new Dictionary<string, string> { ["token"] = token, ["token_type_hint"] = "access_token" }, ct).ConfigureAwait(false);
        return IsOperatorGrant(result);
    }

    internal bool IsOperatorGrant(JsonElement token)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return options.WorkerSubject != Guid.Empty
            && token.TryGetProperty("active", out var active) && active.ValueKind == JsonValueKind.True
            && Field(token, "iss") == options.Issuer && Field(token, "client_id") == "jellyfin-native-roles"
            && Field(token, "sub") == options.WorkerSubject.ToString("D")
            && token.TryGetProperty("aud", out var aud) && HasAudience(aud, options.ClientId)
            && HasAudience(aud, "jellyfin-operator-management")
            && (!token.TryGetProperty("nbf", out var nbf) || nbf.GetInt64() <= now)
            && token.TryGetProperty("exp", out var exp) && exp.GetInt64() > now;
    }

    internal Dictionary<string, Guid> Operators()
    {
        var map = options.AdminUsers.ToDictionary(u => u.Subject, u => u.UserId);
        if (options.WorkerSubject != Guid.Empty)
        {
            lock (_gate)
            {
                foreach (var (subject, user) in Load().Operators)
                {
                    if (user == Guid.Empty) map.Remove(subject);
                    else map[subject] = user;
                }
            }
        }

        return map;
    }

    internal void SetOperator(string subject, Guid id)
    {
        lock (_gate)
        {
            var state = Load();
            state.Operators[subject] = id;
            if (id == Guid.Empty)
            {
                foreach (var entry in state.Links.Where(p => p.Value.Subject == subject && p.Value.Client == options.AdminClient).ToList())
                    state.Links.Remove(entry.Key);
            }

            Save(state);
        }
    }
}
