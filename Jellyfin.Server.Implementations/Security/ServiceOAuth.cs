#pragma warning disable CS1591
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Server.Implementations.Security
{
    internal static class ServiceOAuth
    {
        private static readonly HttpClient Client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, CheckCertificateRevocationList = true }) { Timeout = TimeSpan.FromSeconds(10) };
        private static readonly SemaphoreSlim Gate = new SemaphoreSlim(1);
        private static readonly Dictionary<string, (string Token, DateTimeOffset Until)> Tokens = new Dictionary<string, (string, DateTimeOffset)>();

        private static string Setting(string name) => Environment.GetEnvironmentVariable("MEDIA_OAUTH_" + name) ?? string.Empty;

        private static string Required(string name)
        {
            var value = Setting(name);
            return !string.IsNullOrWhiteSpace(value) ? value : throw new InvalidOperationException("Missing MEDIA_OAUTH_" + name);
        }

        private static Uri Endpoint(string name)
        {
            var uri = new Uri(Required(name), UriKind.Absolute);
            if (uri.Scheme != "https" || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            {
                throw new InvalidOperationException("OAuth requires HTTPS");
            }

            return uri;
        }

        private static async Task<JsonElement> PostAsync(Uri url, AuthenticationHeaderValue auth, Dictionary<string, string> data, CancellationToken cancellation)
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, url);
            message.Headers.Authorization = auth;
            message.Content = new FormUrlEncodedContent(data);
            using var response = await Client.SendAsync(message, cancellation).ConfigureAwait(false);
            var body = await response.EnsureSuccessStatusCode().Content.ReadAsStringAsync(cancellation).ConfigureAwait(false);
            return JsonSerializer.Deserialize<JsonElement>(body);
        }

        private static async Task<AuthenticationHeaderValue> BearerAsync(string resource, string scope, CancellationToken cancellation)
        {
            var key = resource + "\n" + scope;
            await Gate.WaitAsync(cancellation).ConfigureAwait(false);
            try
            {
                var now = DateTimeOffset.UtcNow;
                if (Tokens.TryGetValue(key, out var cached) && cached.Until > now)
                {
                    return new AuthenticationHeaderValue("Bearer", cached.Token);
                }

                var credentials = WebUtility.UrlEncode(Required("CLIENT_ID")) + ":" + WebUtility.UrlEncode(Required("CLIENT_SECRET"));
                var basic = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials)));
                var form = new Dictionary<string, string> { ["grant_type"] = "client_credentials", ["scope"] = scope };
                if (resource.Length > 0)
                {
                    form["resource"] = resource;
                }

                var result = await PostAsync(Endpoint("TOKEN_URL"), basic, form, cancellation).ConfigureAwait(false);
                var token = result.GetProperty("access_token").GetString();
                if (string.IsNullOrWhiteSpace(token) || !string.Equals(result.GetProperty("token_type").GetString(), "Bearer", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("Invalid OAuth token response");
                }

                if (result.TryGetProperty("expires_in", out var lifetime) && lifetime.TryGetInt32(out var seconds) && seconds > 30)
                {
                    Tokens[key] = (token, now.AddSeconds(Math.Min(seconds, 3600) - 30));
                }

                return new AuthenticationHeaderValue("Bearer", token);
            }
            finally
            {
                Gate.Release();
            }
        }

        public static async Task<string?> AuthenticateClientAsync(string header, CancellationToken cancellation)
        {
            if (Setting("ALLOWED_CLIENTS").Length == 0 || !AuthenticationHeaderValue.TryParse(header, out var auth) ||
                !string.Equals(auth.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(auth.Parameter))
            {
                return null;
            }

            try
            {
                var credential = await BearerAsync(string.Empty, "introspection", cancellation).ConfigureAwait(false);
                var form = new Dictionary<string, string> { ["token"] = auth.Parameter, ["token_type_hint"] = "access_token" };
                var data = await PostAsync(Endpoint("INTROSPECTION_URL"), credential, form, cancellation).ConfigureAwait(false);
                var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var audience = data.GetProperty("aud");
                var resource = Required("RESOURCE");
                var id = data.GetProperty("client_id").GetString();
                var valid = data.GetProperty("active").ValueKind == JsonValueKind.True &&
                    !string.IsNullOrWhiteSpace(id) && Required("ALLOWED_CLIENTS").Split(',').Contains(id) &&
                    data.GetProperty("iss").GetString() == Required("ISSUER") &&
                    data.GetProperty("exp").GetInt64() > now &&
                    (!data.TryGetProperty("nbf", out var nbf) || nbf.GetInt64() <= now) &&
                    (!data.TryGetProperty("token_type", out var type) || string.Equals(type.GetString(), "Bearer", StringComparison.OrdinalIgnoreCase)) &&
                    (!data.TryGetProperty("grant_type", out var grant) || grant.GetString() == "client_credentials") &&
                    (audience.ValueKind == JsonValueKind.Array ? audience.EnumerateArray().Any(a => a.GetString() == resource) : audience.GetString() == resource) &&
                    (data.GetProperty("scope").GetString() ?? string.Empty).Split(' ').Contains(Required("SCOPE"));
                return valid ? id : null;
            }
            catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException || ex is JsonException ||
                ex is InvalidOperationException || ex is KeyNotFoundException || ex is FormatException || ex is ArgumentException)
            {
                return null;
            }
        }
    }
}
