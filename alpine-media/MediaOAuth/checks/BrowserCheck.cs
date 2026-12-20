using Microsoft.AspNetCore.DataProtection;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using MediaOAuth;

internal sealed class BrowserCheck : HttpMessageHandler
{
    private readonly RsaSecurityKey key = new(RSA.Create(2048)) { KeyId = "test" };
    private string nonce;
    private string challenge;
    private string subject;
    private const string Issuer = "https://issuer.example";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
    {
        var form = QueryHelpers.ParseQuery(await request.Content.ReadAsStringAsync(cancel));
        var actual = Base64UrlEncoder.Encode(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(form["code_verifier"].ToString())));
        if (actual != challenge || form["redirect_uri"] != "https://media.example/oauth/callback")
            throw new Exception("Incorrect verifier or redirect URI");
        var jwt = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer, Audience = "client", Expires = DateTime.UtcNow.AddMinutes(5),
            SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256),
            Claims = new Dictionary<string, object> { ["sub"] = subject, ["nonce"] = nonce }
        });
        return new HttpResponseMessage { Content = JsonContent.Create(new { id_token = jwt, access_token = "user", token_type = "Bearer" }) };
    }

    public async Task RunAsync()
    {
        Environment.SetEnvironmentVariable("MEDIA_OAUTH_ISSUER", Issuer);
        var builder = new WebHostBuilder().ConfigureServices(services =>
        {
            services.AddDataProtection().UseEphemeralDataProtectionProvider();
            services.AddAuthentication().AddCookie("Forms");
            BrowserOAuth.Register(services);
            services.Configure<OpenIdConnectOptions>("MediaLogin", options =>
            {
                options.Configuration = new OpenIdConnectConfiguration
                {
                    Issuer = Issuer, AuthorizationEndpoint = Issuer + "/authorize", TokenEndpoint = Issuer + "/token"
                };
                options.Configuration.SigningKeys.Add(key);
                options.BackchannelHttpHandler = this;
            });
        }).Configure(app =>
        {
            app.UseAuthentication();
            BrowserOAuth.Use(app);
            app.Run(async context =>
            {
                var session = await context.AuthenticateAsync("Forms");
                context.Response.StatusCode = session.Succeeded ? 200 : 401;
            });
        });
        using var server = new TestServer(builder);
        using var client = server.CreateClient();
        client.BaseAddress = new Uri("https://media.example");
        foreach (var test in new[] { "person", "stranger", "wrong-state" })
        {
            subject = test == "stranger" ? test : "person";
            using var start = await client.GetAsync("/oauth/login");
            var query = QueryHelpers.ParseQuery(start.Headers.Location.Query);
            nonce = query["nonce"].ToString();
            challenge = query["code_challenge"].ToString();
            if (nonce.Length == 0 || challenge.Length == 0 || query["code_challenge_method"] != "S256")
                throw new Exception("Missing nonce or PKCE");
            using var callback = new HttpRequestMessage(HttpMethod.Post, "/oauth/callback");
            callback.Headers.Add("Cookie", string.Join("; ", start.Headers.GetValues("Set-Cookie").Select(x => x.Split(';')[0])));
            callback.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["code"] = "example", ["state"] = test == "wrong-state" ? "bad" : query["state"].ToString()
            });
            using var result = await client.SendAsync(callback);
            if ((int)result.StatusCode != (test == "person" ? 302 : 403))
                throw new Exception($"Browser test {test} got {result.StatusCode}");
            if (test == "person")
            {
                using var home = new HttpRequestMessage(HttpMethod.Get, "/");
                home.Headers.Add("Cookie", string.Join("; ", result.Headers.GetValues("Set-Cookie").Select(x => x.Split(';')[0])));
                using var page = await client.SendAsync(home);
                page.EnsureSuccessStatusCode();
            }
        }
        Console.WriteLine("OIDC code exchange, session cookie, wrong subject and wrong state passed");
    }
}
