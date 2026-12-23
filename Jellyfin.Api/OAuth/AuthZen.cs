using System;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Api.OAuth;

internal sealed class PrivateListener;

/// <summary>Enforces Keycloak AuthZEN decisions on split listeners and OAuth session creation.</summary>
public sealed partial class OAuthService
{
    internal async Task<bool> AllowedAsync(Guid id, bool admin, string action, CancellationToken cancellationToken)
    {
        if (!options.Enabled || !options.AuthZen || id == Guid.Empty)
        {
            return false;
        }

        try
        {
            var subject = admin ? Operators().SingleOrDefault(p => p.Value == id).Key : options.Users.SingleOrDefault(u => u.UserId == id)?.Subject;
            if (!admin && subject is null && scim is not null)
            {
                subject = await scim.SubjectAsync(id, cancellationToken).ConfigureAwait(false);
            }

            if (!Guid.TryParseExact(subject, "D", out _))
            {
                return false;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var token = await GetDirectoryTokenAsync(string.Empty, timeout.Token).ConfigureAwait(false);
            using var http = factory.CreateClient(nameof(OAuthService));
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(options.Issuer.TrimEnd('/') + "/authzen/access/v1/evaluation"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Content = JsonContent.Create(new
            {
                subject = new { type = "user", id = "id:" + subject },
                resource = new { type = "jellyfin", id = admin ? "jellyfin-admin" : "jellyfin-viewer" },
                action = new { name = action }
            });
            using var response = await http.SendAsync(request, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode != System.Net.HttpStatusCode.OK)
            {
                return false;
            }

            var result = await ReadAsync(response, timeout.Token).ConfigureAwait(false);
            return result.TryGetProperty("decision", out var decision) && decision.ValueKind == JsonValueKind.True;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException or FormatException)
        {
            return false;
        }
    }
}
