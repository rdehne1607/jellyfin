using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Api.Scim;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Jellyfin.Server.Integration.Tests.Controllers;

public sealed class ScimControllerTests
{
    private const string ProvisioningToken = "test-only-credential-for-provisioning-12345";

    [Fact]
    public async Task Provisioning_IsScopedAndCannotOverwriteLocalAccounts()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = new ScimFactory();
        using var client = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        var admin = await AuthHelper.CompleteStartupAsync(client);
        var users = host.Services.GetRequiredService<IUserManager>();
        var local = await users.CreateUserAsync("existing");

        using var anonymous = await client.GetAsync("/scim/v2/Users", ct);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ProvisioningToken);
        foreach (var path in new[] { "ServiceProviderConfig", "ResourceTypes", "Schemas", "ResourceTypes/User", "ResourceTypes/Group", "Schemas/urn:ietf:params:scim:schemas:core:2.0:Group" })
        {
            using var discovery = await client.GetAsync("/scim/v2/" + path, ct);
            discovery.EnsureSuccessStatusCode();
        }

        using var denied = await client.PostAsync("/SCIM/Import?dryRun=false", null, ct);
        Assert.False(denied.IsSuccessStatusCode);
        using var missing = await client.GetAsync("/scim/v2/Users/" + local.Id, ct);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        using var conflict = await client.PostAsJsonAsync("/scim/v2/Users", new { userName = "EXISTING", externalId = "1" }, ct);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);

        var body = new { userName = "alice", externalId = "alice-sub", active = true, password = "ignored", roles = new[] { "Administrator" } };
        using var content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/scim+json");
        using var created = await client.PostAsync("/scim/v2/Users", content, ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal("application/scim+json", created.Content.Headers.ContentType?.MediaType);
        var user = users.GetUserByName("Alice")!;
        Assert.False(string.IsNullOrEmpty(user.Password));
        Assert.False(user.HasPermission(PermissionKind.IsAdministrator));
        var location = created.Headers.Location!;
        using var duplicate = await client.PostAsJsonAsync("/scim/v2/Users", new { userName = "other", externalId = "alice-sub" }, ct);
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        using var found = await client.GetAsync("/scim/v2/Users?filter=userName%20eq%20%22ALICE%22", ct);
        var list = await found.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal(1, list.GetProperty("totalResults").GetInt32());
        Assert.Equal(user.Id, list.GetProperty("Resources")[0].GetProperty("id").GetGuid());
        Assert.DoesNotContain("password", list.ToString(), StringComparison.OrdinalIgnoreCase);

        var invalid = new { Operations = new[] { new { op = "replace", path = "userName", value = "hijacked" }, new { op = "add", path = "roles", value = "admin" } } };
        using var rejected = await client.PatchAsJsonAsync(location, invalid, ct);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Equal("alice", users.GetUserById(user.Id)!.Username);
        var patch = new { Operations = new[] { new { op = "Replace", path = "active", value = "False" } } };
        using var disabled = await client.PatchAsJsonAsync(location, patch, ct);
        disabled.EnsureSuccessStatusCode();
        Assert.True(users.GetUserById(user.Id)!.HasPermission(PermissionKind.IsDisabled));
        using var replaced = await client.PutAsJsonAsync(location, new { userName = "renamed", active = true }, ct);
        replaced.EnsureSuccessStatusCode();
        Assert.Equal(user.Id, users.GetUserByName("renamed")!.Id);
        Assert.False(users.GetUserById(user.Id)!.HasPermission(PermissionKind.IsDisabled));
        Assert.Equal(local.Id, users.GetUserByName("existing")!.Id);
        using var deleted = await client.DeleteAsync(location, ct);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        using var gone = await client.GetAsync(location, ct);
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
        Assert.True(users.GetUserById(user.Id)!.HasPermission(PermissionKind.IsDisabled));
        Assert.NotEmpty(admin);
    }

    [Fact]
    public async Task Import_PreviewsPaginatesAndPreservesExistingAccounts()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = new ScimFactory();
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.AddAuthHeader(await AuthHelper.CompleteStartupAsync(client));
        var users = host.Services.GetRequiredService<IUserManager>();
        var local = await users.CreateUserAsync("existing");
        using var preview = await client.PostAsync("/SCIM/Import", null, ct);
        preview.EnsureSuccessStatusCode();
        var report = await preview.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.True(report.GetProperty("DryRun").GetBoolean());
        Assert.Equal(2, report.GetProperty("Created").GetInt32());
        Assert.Null(users.GetUserByName("one"));

        host.Broken = true;
        using var broken = await client.PostAsync("/SCIM/Import?dryRun=false", null, ct);
        Assert.Equal(HttpStatusCode.BadGateway, broken.StatusCode);
        Assert.Null(users.GetUserByName("one"));
        host.Broken = false;
        using var applied = await client.PostAsync("/SCIM/Import?dryRun=false", null, ct);
        applied.EnsureSuccessStatusCode();
        var first = users.GetUserByName("one")!;
        Assert.False(string.IsNullOrEmpty(first.Password));
        Assert.True(users.GetUserByName("two")!.HasPermission(PermissionKind.IsDisabled));
        Assert.False(users.GetUserById(local.Id)!.HasPermission(PermissionKind.IsDisabled));
        host.Rename = true;
        using var repeated = await client.PostAsync("/SCIM/Import?dryRun=false", null, ct);
        repeated.EnsureSuccessStatusCode();
        Assert.Equal(first.Id, users.GetUserByName("changed")!.Id);
        Assert.Equal(first.Password, users.GetUserById(first.Id)!.Password);
        Assert.Equal(local.Id, users.GetUserByName("existing")!.Id);
        var repeatedReport = await repeated.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal(0, repeatedReport.GetProperty("Created").GetInt32());
        Assert.Equal(1, repeatedReport.GetProperty("Updated").GetInt32());
        Assert.Equal(1, repeatedReport.GetProperty("Unchanged").GetInt32());
        host.SuspendWithConflict = true;
        using var suspend = await client.PostAsync("/SCIM/Import?dryRun=false", null, ct);
        suspend.EnsureSuccessStatusCode();
        Assert.True(users.GetUserById(first.Id)!.HasPermission(PermissionKind.IsDisabled));
        Assert.Equal("changed", users.GetUserById(first.Id)!.Username);
        Assert.False(users.GetUserById(local.Id)!.HasPermission(PermissionKind.IsDisabled));
    }

    [Fact]
    public async Task Groups_EnforceSourceBoundariesAndReconcileOverlappingRoles()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = new ScimFactory();
        using var client = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await AuthHelper.CompleteStartupAsync(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ProvisioningToken);
        var users = host.Services.GetRequiredService<IUserManager>();
        var local = await users.CreateUserAsync("local");
        using var user = await client.PostAsJsonAsync("/scim/v2/Users", new { userName = "member", roles = new[] { new { value = "curator" } } }, ct);
        var userUri = user.EnsureSuccessStatusCode().Headers.Location!;
        var id = users.GetUserByName("member")!.Id;
        bool Allowed(PermissionKind kind) => users.GetUserById(id)!.HasPermission(kind);
        Assert.True(Allowed(PermissionKind.EnableCollectionManagement));
        Assert.False(Allowed(PermissionKind.EnableContentDeletion));

        var members = new[] { new { value = id.ToString("D"), type = "User" } };
        var group = new { displayName = "Editors", externalId = "writers", members };
        using var create = await client.PostAsJsonAsync("/scim/v2/Groups", group, ct);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var location = create.Headers.Location!;
        var saved = await create.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal(id, saved.GetProperty("members")[0].GetProperty("value").GetGuid());
        Assert.True(Allowed(PermissionKind.EnableContentDeletion));
        using var duplicate = await client.PostAsJsonAsync("/scim/v2/Groups", group, ct);
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        using var read = await client.GetAsync(userUri, ct);
        var account = await read.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal(saved.GetProperty("id").GetString(), account.GetProperty("groups")[0].GetProperty("value").GetString());
        Assert.Equal("curator", account.GetProperty("roles")[0].GetProperty("value").GetString());

        var invalid = new
        {
            Operations = new object[]
            {
                new { op = "replace", path = "displayName", value = "bad" },
                new { op = "add", path = "members", value = new[] { new { value = local.Id } } }
            }
        };
        using var reject = await client.PatchAsJsonAsync(location, invalid, ct);
        Assert.Equal(HttpStatusCode.BadRequest, reject.StatusCode);
        Assert.False(users.GetUserById(local.Id)!.HasPermission(PermissionKind.EnableContentDeletion));
        using var search = await client.GetAsync("/scim/v2/Groups?filter=displayName%20eq%20%22EDITORS%22", ct);
        var result = await search.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal(1, result.GetProperty("totalResults").GetInt32());
        Assert.Equal(1, result.GetProperty("Resources")[0].GetProperty("members").GetArrayLength());

        var removeRole = new { Operations = new[] { new { op = "remove", path = "roles[value eq \"curator\"]" } } };
        using var direct = await client.PatchAsJsonAsync(userUri, removeRole, ct);
        direct.EnsureSuccessStatusCode();
        Assert.True(Allowed(PermissionKind.EnableCollectionManagement));
        var removeMember = new { Operations = new[] { new { op = "Remove", path = $"members[value eq \"{id:D}\"]" } } };
        using var remove = await client.PatchAsJsonAsync(location, removeMember, ct);
        remove.EnsureSuccessStatusCode();
        Assert.False(Allowed(PermissionKind.EnableCollectionManagement));
        Assert.False(Allowed(PermissionKind.EnableContentDeletion));

        var nestedMember = new { Operations = new[] { new { op = "add", path = "members", value = new[] { new { value = id, type = "Group" } } } } };
        using var nested = await client.PatchAsJsonAsync(location, nestedMember, ct);
        Assert.Equal(HttpStatusCode.BadRequest, nested.StatusCode);
        var addMember = new { Operations = new[] { new { op = "add", path = "members", value = members } } };
        using var add = await client.PatchAsJsonAsync(location, addMember, ct);
        add.EnsureSuccessStatusCode();
        Assert.True(Allowed(PermissionKind.EnableContentDeletion));
        using var replace = await client.PutAsJsonAsync(location, new { displayName = "New name", members }, ct);
        replace.EnsureSuccessStatusCode();
        Assert.True(Allowed(PermissionKind.EnableContentDeletion));
        using var deleted = await client.DeleteAsync(location, ct);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.False(Allowed(PermissionKind.EnableContentDeletion));
        Assert.False(Allowed(PermissionKind.IsAdministrator));
        using var gone = await client.GetAsync(location, ct);
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);

        using var recreate = await client.PostAsJsonAsync("/scim/v2/Groups", group, ct);
        recreate.EnsureSuccessStatusCode();
        using var deprovision = await client.DeleteAsync(userUri, ct);
        Assert.Equal(HttpStatusCode.NoContent, deprovision.StatusCode);
        Assert.False(Allowed(PermissionKind.EnableContentDeletion));
        Assert.True(Allowed(PermissionKind.IsDisabled));
        using var empty = await client.GetAsync(recreate.Headers.Location, ct);
        var remaining = await empty.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal(0, remaining.GetProperty("members").GetArrayLength());
    }

    [Fact]
    public async Task Import_ReconcilesCompleteGroupSnapshotsAndDirectRoles()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = new ScimFactory { SyncGroups = true, BrokenGroups = true };
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.AddAuthHeader(await AuthHelper.CompleteStartupAsync(client));
        var users = host.Services.GetRequiredService<IUserManager>();
        var local = await users.CreateUserAsync("existing");
        const string Apply = "/SCIM/Import?dryRun=false";
        using var broken = await client.PostAsync(Apply, null, ct);
        Assert.Equal(HttpStatusCode.BadGateway, broken.StatusCode);
        Assert.Null(users.GetUserByName("one"));

        host.BrokenGroups = false;
        using var preview = await client.PostAsync("/SCIM/Import", null, ct);
        var plan = await preview.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal(2, plan.GetProperty("GroupsCreated").GetInt32());
        Assert.Equal(1, plan.GetProperty("MembershipsAdded").GetInt32());
        Assert.Equal(2, plan.GetProperty("MembershipsSkipped").GetInt32());
        Assert.Null(users.GetUserByName("one"));
        using var applied = await client.PostAsync(Apply, null, ct);
        applied.EnsureSuccessStatusCode();
        var user = users.GetUserByName("one")!;
        Assert.True(user.HasPermission(PermissionKind.EnableCollectionManagement));
        Assert.True(user.HasPermission(PermissionKind.EnableContentDeletion));
        Assert.False(users.GetUserById(local.Id)!.HasPermission(PermissionKind.EnableContentDeletion));
        using var repeated = await client.PostAsync(Apply, null, ct);
        var repeat = await repeated.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal(2, repeat.GetProperty("GroupsUnchanged").GetInt32());
        Assert.Equal(0, repeat.GetProperty("Updated").GetInt32());

        host.ClearRoles = true;
        using var dry = await client.PostAsync("/SCIM/Import", null, ct);
        var diff = await dry.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal(1, diff.GetProperty("GroupsDeleted").GetInt32());
        Assert.Equal(1, diff.GetProperty("GroupsUpdated").GetInt32());
        Assert.Equal(1, diff.GetProperty("MembershipsRemoved").GetInt32());
        Assert.True(users.GetUserById(user.Id)!.HasPermission(PermissionKind.EnableContentDeletion));
        using var changed = await client.PostAsync(Apply, null, ct);
        changed.EnsureSuccessStatusCode();
        Assert.False(users.GetUserById(user.Id)!.HasPermission(PermissionKind.EnableContentDeletion));
        Assert.False(users.GetUserById(user.Id)!.HasPermission(PermissionKind.EnableCollectionManagement));
    }

    private sealed class ScimFactory : JellyfinApplicationFactory
    {
        internal bool SyncGroups { get; init; }

        internal bool BrokenGroups { get; set; }

        internal bool ClearRoles { get; set; }

        internal bool Broken { get; set; }

        internal bool Rename { get; set; }

        internal bool SuspendWithConflict { get; set; }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Scim:Enabled"] = "true",
                ["Scim:ProvisioningToken"] = ProvisioningToken,
                ["Scim:DirectoryUrl"] = "https://directory.example/v2",
                ["Scim:DirectoryToken"] = "directory-read-only",
                ["Scim:PageSize"] = "2",
                ["Scim:SyncGroups"] = SyncGroups.ToString(),
                ["Scim:RoleMappings:0:Role"] = "curator",
                ["Scim:RoleMappings:0:DirectSources:0"] = "inbound",
                ["Scim:RoleMappings:0:DirectSources:1"] = "directory",
                ["Scim:RoleMappings:0:Permissions:EnableCollectionManagement"] = "true",
                ["Scim:RoleMappings:1:Role"] = "editor",
                ["Scim:RoleMappings:1:Permissions:EnableContentDeletion"] = "true",
                ["Scim:GroupMappings:0:Source"] = "inbound",
                ["Scim:GroupMappings:0:GroupId"] = "writers",
                ["Scim:GroupMappings:0:Roles:0"] = "editor",
                ["Scim:GroupMappings:0:Roles:1"] = "curator",
                ["Scim:GroupMappings:1:Source"] = "directory",
                ["Scim:GroupMappings:1:GroupId"] = "writers",
                ["Scim:GroupMappings:1:Roles:0"] = "editor"
            }));
            builder.ConfigureServices(services => services.AddHttpClient(nameof(ScimDirectory))
                .ConfigurePrimaryHttpMessageHandler(() => new DirectoryHandler(this)));
        }
    }

    private sealed class DirectoryHandler(ScimFactory host) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("Bearer directory-read-only", request.Headers.Authorization?.ToString());
            if (request.RequestUri!.AbsolutePath == "/v2/Groups")
            {
                Assert.True(host.SyncGroups);
                var pageOne = request.RequestUri.Query.Contains("startIndex=1", StringComparison.Ordinal);
                if (!pageOne && host.BrokenGroups)
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway));
                }

                var groups = new[]
                {
                    new { id = "writers", displayName = "Writers", members = host.ClearRoles ? Array.Empty<ScimValue>() : new[] { new ScimValue("a"), new ScimValue("c"), new ScimValue("absent") } },
                    new { id = "other", displayName = "Unmapped", members = Array.Empty<ScimValue>() }
                };
                var page = new { totalResults = host.ClearRoles ? 1 : 2, startIndex = pageOne ? 1 : 2, Resources = pageOne ? groups[..1] : groups[1..] };
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(page) });
            }

            Assert.Equal("/v2/Users", request.RequestUri.AbsolutePath);
            Assert.Contains("count=2", request.RequestUri.Query, StringComparison.Ordinal);
            var first = request.RequestUri.Query.Contains("startIndex=1", StringComparison.Ordinal);
            if (!first && host.Broken)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway));
            }

            var records = new object[]
            {
                new { id = "a", userName = host.SuspendWithConflict ? "existing" : host.Rename ? "changed" : "one", active = !host.SuspendWithConflict, roles = host.SyncGroups && !host.ClearRoles ? new[] { "curator" } : Array.Empty<string>() },
                new { id = "b", userName = "two", active = false },
                new { id = "c", userName = "EXISTING", active = false }
            };
            var response = new { totalResults = 3, startIndex = first ? 1 : 3, Resources = first ? records[..2] : records[2..] };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(response) });
        }
    }
}
