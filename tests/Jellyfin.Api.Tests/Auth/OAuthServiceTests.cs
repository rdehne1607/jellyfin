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

    private OAuthService CreateService(Provider provider, string scope)
    {
        var options = new OAuthOptions
        {
            Enabled = true,
            Resource = Resource,
            Issuer = Issuer,
            ClientId = "server",
            ClientSecret = "test-secret",
            Clients = { ["web"] = "browser" },
            Users = [new OAuthUser { Subject = "subject", UserId = _userId }],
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
                case Issuer + "/introspect":
                    Assert.Equal("Bearer machine-token", request.Headers.Authorization!.ToString());
                    Assert.Contains("token=user-grant", await request.Content!.ReadAsStringAsync(cancellationToken), StringComparison.Ordinal);
                    Introspected = true;
                    return Json(new
                    {
                        active = scenario != "inactive",
                        aud = new[] { scenario == "wrong-resource" ? "other" : Resource },
                        iss = scenario == "wrong-issuer" ? "other" : Issuer,
                        scope = scenario == "wrong-scope" ? "openid" : "openid jellyfin",
                        sub = scenario == "unmapped" ? "SUBJECT" : "subject",
                        client_id = scenario == "machine" ? "server" : "browser",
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
