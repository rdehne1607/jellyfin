using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Api.OAuth;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Moq;
using Xunit;

namespace Jellyfin.Api.Tests.Auth;

public sealed class OAuthServiceTests
{
    private const string Issuer = "https://identity.example/tenant";
    private const string Resource = "https://media.example/jellyfin";
    private readonly Guid _userId = Guid.NewGuid();
    [Fact]
    public void RoleWorkerRequiresServiceSubjectAndBothAudiences()
    {
        var subject = Guid.NewGuid();
        var options = new OAuthOptions { WorkerSubject = subject, Issuer = Issuer, ClientId = "resource" };
        var service = new OAuthService(options, Mock.Of<IHttpClientFactory>());
        bool Valid(Guid sub, string client, string audience, int ttl = 30) =>
            service.IsOperatorGrant(System.Text.Json.JsonSerializer.SerializeToElement(new
            {
                active = true, iss = Issuer, sub, client_id = client, aud = new[] { "resource", audience },
                exp = DateTimeOffset.UtcNow.AddSeconds(ttl).ToUnixTimeSeconds()
            }));
        const string worker = "jellyfin-native-roles";
        const string scope = "jellyfin-operator-management";
        Assert.True(Valid(subject, worker, scope));
        Assert.False(Valid(Guid.NewGuid(), worker, scope));
        Assert.False(Valid(subject, "browser", scope));
        Assert.False(Valid(subject, worker, "other"));
        Assert.False(Valid(subject, worker, scope, -60));
        options.WorkerSubject = Guid.Empty;
        Assert.False(Valid(Guid.Empty, worker, scope));
    }

    [Fact]
    public async Task SignedLogoutIsScopedPersistentAndReplaySafe()
    {
        using var rsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = "logout" };
        using var provider = new Provider("valid", JsonWebKeyConverter.ConvertFromRSASecurityKey(
            new RsaSecurityKey(rsa.ExportParameters(false)) { KeyId = "logout" }));
        var dir = System.IO.Directory.CreateTempSubdirectory();
        try
        {
            var options = new OAuthOptions
            {
                Enabled = true, SsoOnly = true, Issuer = Issuer, SessionDirectory = dir.FullName,
                Clients = { ["web"] = "browser", ["ios"] = "ios" }, AdminClient = "admin"
            };
            var factory = new Mock<IHttpClientFactory>();
            factory.Setup(f => f.CreateClient(nameof(OAuthService))).Returns(() => new HttpClient(provider, false));
            var service = new OAuthService(options, factory.Object);
            string Sign(string sid, string client, string kind, int delta = 0)
            {
                var claims = new Dictionary<string, object> { ["sub"] = "subject", ["sid"] = sid, ["jti"] = Guid.NewGuid().ToString() };
                if (kind != "id") claims["events"] = new Dictionary<string, object> { ["http://schemas.openid.net/event/backchannel-logout"] = new Dictionary<string, object>() };
                if (kind == "nonce") claims["nonce"] = "unexpected";
                return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
                {
                    Issuer = Issuer, Audience = client, IssuedAt = DateTime.UtcNow.AddSeconds(delta),
                    SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256), Claims = claims
                });
            }

            var ct = TestContext.Current.CancellationToken;
            var grant = Sign("one", "browser", "id");
            Assert.True(service.Bind("first", _userId, grant, true));
            Assert.True(service.Bind("second", _userId, Sign("two", "browser", "id"), true));
            Assert.True(service.Bind("phone", _userId, Sign("one", "ios", "id"), false));
            service = new OAuthService(options, factory.Object);
            Assert.Equal(grant, service.Find("first", _userId, false)?.Hint);
            Assert.Null(service.Find("first", _userId, true));
            Assert.Null(service.Find("old-password-session", _userId, false));
            Assert.Null(await service.RevokeAsync(grant, ct));
            Assert.Null(await service.RevokeAsync(Sign("one", "browser", "nonce"), ct));
            Assert.Null(await service.RevokeAsync(Sign("one", "other", "logout"), ct));
            Assert.Null(await service.RevokeAsync(Sign("one", "browser", "logout", -600), ct));
            var logout = Sign("one", "browser", "logout");
            Assert.Null(await service.RevokeAsync(logout.Substring(0, logout.LastIndexOf('.') + 1) + "AAA", ct));
            Assert.Single((await service.RevokeAsync(logout, ct))!);
            Assert.Null(service.Find("first", _userId, false));
            Assert.NotNull(service.Find("second", _userId, false));
            Assert.NotNull(service.Find("phone", _userId, false));
            Assert.False(service.Bind("replay", _userId, grant, true));
            Assert.True(service.Bind("fresh", _userId, Sign("one", "browser", "id", 2), true));
            Assert.Empty((await service.RevokeAsync(logout, ct))!);
            Assert.NotNull(service.Find("fresh", _userId, false));
        }
        finally
        {
            dir.Delete(true);
        }
    }


    [Theory]
    [InlineData("valid", true)]
    [InlineData("inactive", false)]
    [InlineData("expired", false)]
    [InlineData("wrong-resource", false)]
    [InlineData("wrong-issuer", false)]
    [InlineData("machine", false)]
    [InlineData("wrong-scope", false)]
    [InlineData("unmapped", false)]
    [InlineData("bad-discovery", false)]
    public async Task IntrospectionRequiresMappedUserGrant(string scenario, bool accepted)
    {
        using var provider = new Provider(scenario);
        var service = CreateService(provider, "jellyfin");
        var result = await service.AuthenticateAsync(new OAuthLogin { Platform = "web" }, "user-grant", TestContext.Current.CancellationToken);
        Assert.Equal(accepted ? _userId : (Guid?)null, result);
        Assert.Equal(scenario != "bad-discovery", provider.Introspected);
    }

    [Theory]
    [InlineData("valid", true)]
    [InlineData("wrong-nonce", false)]
    [InlineData("wrong-subject", false)]
    [InlineData("wrong-audience", false)]
    [InlineData("wrong-key", false)]
    public async Task OpenIdRequiresSignedIdentityBoundToGrant(string scenario, bool accepted)
    {
        using var rsa = RSA.Create(2048);
        using var other = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = "test" };
        var publicKey = new RsaSecurityKey((scenario == "wrong-key" ? other : rsa).ExportParameters(false)) { KeyId = "test" };
        using var provider = new Provider(scenario, JsonWebKeyConverter.ConvertFromRSASecurityKey(publicKey));
        var service = CreateService(provider, "openid jellyfin");
        var idToken = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = scenario == "wrong-audience" ? "other" : "browser",
            SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256),
            Claims = new Dictionary<string, object>
            {
                ["sub"] = scenario == "wrong-subject" ? "other" : "subject",
                ["nonce"] = "client-nonce"
            }
        });
        var login = new OAuthLogin { Platform = "web", IdToken = idToken, Nonce = scenario == "wrong-nonce" ? "other" : "client-nonce" };
        var result = await service.AuthenticateAsync(login, "user-grant", TestContext.Current.CancellationToken);
        Assert.Equal(accepted ? _userId : (Guid?)null, result);
    }

    [Theory]
    [InlineData("basic", true)]
    [InlineData("missing-group", false)]
    public async Task RequiresExactGroupAndKeycloakIntrospection(string scenario, bool expected)
    {
        using var provider = new Provider(scenario);
        var service = CreateService(provider, "jellyfin", true);
        var login = new OAuthLogin { Platform = "web" };
        var result = await service.AuthenticateAsync(login, "user-grant", TestContext.Current.CancellationToken);
        Assert.Equal(expected ? _userId : (Guid?)null, result);
        Assert.Null(await service.AuthenticateAsync(login, "user-grant", TestContext.Current.CancellationToken, true));
    }

    [Theory]
    [InlineData("permit", true)]
    [InlineData("deny", false)]
    [InlineData("unavailable", false)]
    [InlineData("malformed", false)]
    public async Task AuthZenRequiresExplicitDecision(string scenario, bool expected)
    {
        using var provider = new Provider(scenario);
        var service = CreateService(provider, "openid jellyfin", zen: true);
        Assert.Equal(expected, await service.AllowedAsync(_userId, false, "read", TestContext.Current.CancellationToken));
        Assert.False(await service.AllowedAsync(_userId, true, "read", TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("operator", true)]
    [InlineData("operator-no-group", false)]
    [InlineData("operator-public-client", false)]
    public async Task PrivateOperatorRequiresIndependentClientAudienceAndGroup(string scenario, bool expected)
    {
        using var rsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = "operator" };
        using var provider = new Provider(scenario, JsonWebKeyConverter.ConvertFromRSASecurityKey(
            new RsaSecurityKey(rsa.ExportParameters(false)) { KeyId = "operator" }));
        var options = new OAuthOptions
        {
            Enabled = true,
            Resource = Resource,
            Issuer = Issuer,
            AdminResource = "https://private.example",
            AdminClient = "private",
            AdminGroup = "/admins",
            AdminUsers = [new OAuthUser { UserId = _userId, Subject = "subject" }],
            ClientId = "server",
            ClientSecret = "test-secret",
            Clients = { ["web"] = "browser" }
        };
        options.Validate();
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(nameof(OAuthService))).Returns(() => new HttpClient(provider, false));
        var service = new OAuthService(options, factory.Object);
        var id = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = "private",
            SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256),
            Claims = new Dictionary<string, object> { ["sub"] = "subject", ["nonce"] = "challenge" }
        });
        var login = new OAuthLogin { Platform = "web", IdToken = id, Nonce = "challenge" };
        var ct = TestContext.Current.CancellationToken;
        Assert.Null(await service.AuthenticateAsync(login, "user-grant", ct));
        Assert.Equal(expected ? _userId : (Guid?)null, await service.AuthenticateAsync(login, "user-grant", ct, true));
    }

    private OAuthService CreateService(Provider provider, string scope, bool basic = false, bool zen = false)
    {
        var options = new OAuthOptions
        {
            Enabled = true,
            Resource = Resource,
            Issuer = Issuer,
            ClientId = "server",
            ClientSecret = "test-secret",
            Clients = { ["web"] = "browser" },
            BasicIntrospection = basic,
            ViewerGroup = basic ? "/jellyfin-users" : "",
            AuthZen = zen,
            Users = [new OAuthUser { Subject = zen ? _userId.ToString("D") : "subject", UserId = _userId }],
            Scope = scope
        };
        options.Validate();
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(nameof(OAuthService))).Returns(() => new HttpClient(provider, false));
        return new OAuthService(options, factory.Object);
    }

    private sealed class Provider(string scenario, JsonWebKey? key = null) : HttpMessageHandler
    {
        public bool Introspected { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            switch (request.RequestUri!.AbsoluteUri)
            {
                case Issuer + "/.well-known/openid-configuration":
                    return Json(new
                    {
                        issuer = scenario == "bad-discovery" ? "https://other.example" : Issuer,
                        token_endpoint = Issuer + "/token",
                        introspection_endpoint = Issuer + "/introspect",
                        jwks_uri = Issuer + "/keys"
                    });
                case Issuer + "/token":
                    Assert.Equal("Basic c2VydmVyOnRlc3Qtc2VjcmV0", request.Headers.Authorization!.ToString());
                    Assert.Contains("grant_type=client_credentials", await request.Content!.ReadAsStringAsync(cancellationToken), StringComparison.Ordinal);
                    return Json(new { access_token = "machine-token", token_type = "Bearer" });
                case Issuer + "/authzen/access/v1/evaluation":
                    Assert.Equal("Bearer machine-token", request.Headers.Authorization!.ToString());
                    var body = await request.Content!.ReadAsStringAsync(cancellationToken);
                    Assert.Contains("id:", body, StringComparison.Ordinal);
                    Assert.Contains("jellyfin-viewer", body, StringComparison.Ordinal);
                    return scenario switch
                    {
                        "unavailable" => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
                        "malformed" => Json(new { decision = "true" }),
                        _ => Json(new { decision = scenario == "permit" })
                    };
                case Issuer + "/introspect":
                    Assert.Equal(scenario is "basic" or "missing-group" ? "Basic c2VydmVyOnRlc3Qtc2VjcmV0" : "Bearer machine-token", request.Headers.Authorization!.ToString());
                    Assert.Contains("token=user-grant", await request.Content!.ReadAsStringAsync(cancellationToken), StringComparison.Ordinal);
                    Introspected = true;
                    return Json(new
                    {
                        active = scenario != "inactive",
                        jellyfin_groups = new[] { scenario is "operator" or "operator-public-client" ? "/admins" : scenario == "missing-group" ? "/other" : "/jellyfin-users" },
                        aud = new[] { scenario.StartsWith("operator", StringComparison.Ordinal) ? "https://private.example" : scenario == "wrong-resource" ? "other" : Resource },
                        iss = scenario == "wrong-issuer" ? "other" : Issuer,
                        scope = scenario == "wrong-scope" ? "openid" : "openid jellyfin",
                        sub = scenario == "unmapped" ? "SUBJECT" : "subject",
                        client_id = scenario is "operator" or "operator-no-group" ? "private" : scenario == "machine" ? "server" : "browser",
                        exp = DateTimeOffset.UtcNow.AddMinutes(scenario == "expired" ? -1 : 1).ToUnixTimeSeconds()
                    });
                case Issuer + "/keys":
                    return Json(new { keys = new[] { key } });
                default:
                    throw new InvalidOperationException();
            }
        }

        private static HttpResponseMessage Json<T>(T body)
            => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }
}
