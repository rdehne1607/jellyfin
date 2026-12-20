using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Jellyfin.Api.Models.StartupDtos;
using Jellyfin.Extensions.Json;
using MediaBrowser.Controller.Authentication;
using MediaBrowser.Model.QuickConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Jellyfin.Server.Integration.Tests;

public sealed class PrivateListenerTests
{
    [Fact]
    public async Task SplitListeners_EnforceIsolationAndPreserveClientLogin()
    {
        var ct = TestContext.Current.CancellationToken;
        using var factory = new JellyfinApplicationFactory { AdminPort = 8097 };
        var connection = new TestConnection();
        using var host = factory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton<IStartupFilter>(connection)));
        using var client = host.CreateClient();
        using var admin = host.CreateClient();
        client.DefaultRequestHeaders.Host = "admin.test:8097";
        client.DefaultRequestHeaders.Add("X-Forwarded-Port", "8097");
        client.DefaultRequestHeaders.Add("X-Forwarded-Host", "admin.test:8097");
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/System/Info/Public", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/Startup/User", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync("/Startup/Complete", null, ct)).StatusCode);

        connection.Port = 8097;
        var initial = await admin.GetFromJsonAsync<StartupUserDto>("/Startup/User", JsonDefaults.Options, ct);
        var token = await AuthHelper.CompleteStartupAsync(admin);
        admin.DefaultRequestHeaders.AddAuthHeader(token);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/System/Configuration", ct)).StatusCode);
        using var created = await admin.PostAsJsonAsync("/Users/New", new { Name = "viewer", Password = "watch-it" }, ct);
        created.EnsureSuccessStatusCode();
        using var key = await admin.PostAsync("/Auth/Keys?app=testing", null, ct);
        key.EnsureSuccessStatusCode();
        var apiKey = await key.Content.ReadFromJsonAsync<AuthenticationResult>(JsonDefaults.Options, ct);
        Assert.False(string.IsNullOrEmpty(apiKey?.AccessToken));

        connection.Port = 8096;
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync("/Users/Me", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/System/Info/Public?ApiKey=" + apiKey!.AccessToken, ct)).StatusCode);
        client.DefaultRequestHeaders.Add(AuthHelper.AuthHeaderName, AuthHelper.DummyAuthHeader);
        using var denied = await client.PostAsJsonAsync("/Users/AuthenticateByName", new { Username = initial!.Name, Pw = initial.Password }, ct);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        using var login = await client.PostAsJsonAsync("/Users/AuthenticateByName", new { Username = "viewer", Pw = "watch-it" }, ct);
        login.EnsureSuccessStatusCode();
        var viewer = await login.Content.ReadFromJsonAsync<AuthenticationResult>(JsonDefaults.Options, ct);
        client.DefaultRequestHeaders.Remove(AuthHelper.AuthHeaderName);
        client.DefaultRequestHeaders.AddAuthHeader(viewer!.AccessToken);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/Users/Me", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/Items", ct)).StatusCode);
        foreach (var path in new[] { "/Auth/Keys", "/ScheduledTasks", "/Plugins", "/System/Configuration", "/System/Logs", "/api-docs/openapi.json", "/scim/v2/Users", "/Users" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(path, ct)).StatusCode);
        }

        foreach (var path in new[] { "/Users/New", "/Library/Refresh", "/System/Restart", "/System/Shutdown" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync(path, null, ct)).StatusCode);
        }

        var socket = host.Server.CreateWebSocketClient();
        socket.ConfigureRequest = request => request.Headers.Authorization = AuthHelper.DummyAuthHeader + $", Token={token}";
        await Assert.ThrowsAsync<InvalidOperationException>(() => socket.ConnectAsync(new Uri("ws://localhost/socket"), ct));
        socket.ConfigureRequest = request => request.Headers.Authorization = AuthHelper.DummyAuthHeader + $", Token={viewer.AccessToken}";
        using var connected = await socket.ConnectAsync(new Uri("ws://localhost/socket"), ct);
        Assert.Equal(System.Net.WebSockets.WebSocketState.Open, connected.State);
        await connected.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "Done", ct);

        connection.Port = 8920;
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync("/Auth/Keys", ct)).StatusCode);
        connection.Port = 8097;
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/Auth/Keys", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/Auth/Keys", ct)).StatusCode);

        // An administrator approving a TV on the private listener must not leak the token to a public client.
        using var tv = host.CreateClient();
        tv.DefaultRequestHeaders.Add(AuthHelper.AuthHeaderName, "MediaBrowser Client=TV, DeviceId=television, Device=TV, Version=1.0");
        connection.Port = 8096;
        using var pairing = await tv.PostAsync("/QuickConnect/Initiate", null, ct);
        pairing.EnsureSuccessStatusCode();
        var code = await pairing.Content.ReadFromJsonAsync<QuickConnectResult>(JsonDefaults.Options, ct);
        connection.Port = 8097;
        using var approval = await admin.PostAsync("/QuickConnect/Authorize?code=" + code!.Code, null, ct);
        approval.EnsureSuccessStatusCode();
        connection.Port = 8096;
        using var redeem = await tv.PostAsJsonAsync("/Users/AuthenticateWithQuickConnect", new { code.Secret }, ct);
        Assert.Equal(HttpStatusCode.Forbidden, redeem.StatusCode);
    }

    // TestServer has no TCP socket. Set the connection feature independently of request headers.
    private sealed class TestConnection : IStartupFilter
    {
        public int Port { get; set; } = 8096;

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
            => app =>
            {
                app.Use((context, nextRequest) =>
                {
                    context.Connection.LocalPort = Port;
                    return nextRequest(context);
                });
                next(app);
            };
    }
}
