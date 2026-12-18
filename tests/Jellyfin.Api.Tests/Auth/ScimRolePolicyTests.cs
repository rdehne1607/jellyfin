using System;
using Jellyfin.Api.OAuth;
using Jellyfin.Api.Scim;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Xunit;

namespace Jellyfin.Api.Tests.Auth;

public sealed class ScimRolePolicyTests
{
    [Theory]
    [InlineData("IsAdministrator")]
    [InlineData("IsDisabled")]
    [InlineData("IsHidden")]
    [InlineData("0")]
    [InlineData("EnableMadeUpPermission")]
    public void RejectsUnsafePermissionNames(string permission)
    {
        var options = Options();
        options.RoleMappings[0].Permissions.Add(permission, true);
        Assert.Throws<InvalidOperationException>(() => options.Validate(new OAuthOptions()));
    }

    [Fact]
    public void RejectsUnknownGroupRole()
    {
        var options = Options();
        options.GroupMappings[0].Roles = ["typo"];
        Assert.Throws<InvalidOperationException>(() => options.Validate(new OAuthOptions()));
    }

    [Fact]
    public void DenialOverridesGrantsAndLastRemovalRestoresLocalPolicy()
    {
        var options = Options();
        options.Validate(new OAuthOptions());
        var identity = Account();
        var user = identity.User;
        user.SetPermission(PermissionKind.EnableContentDeletion, true);
        user.SetPermission(PermissionKind.EnableRemoteAccess, false);
        var group = ScimGroups.Create("inbound", "team", "Members");
        identity.Groups.Add(group);
        ScimRolePolicy.SetRoles(identity, [new("restricted"), new("restricted")]);
        Assert.Single(ScimRolePolicy.DirectRoles(identity));
        Assert.True(ScimRolePolicy.Apply(options, identity));
        Assert.False(user.HasPermission(PermissionKind.EnableContentDeletion));
        Assert.False(ScimRolePolicy.Apply(options, identity));
        ScimRolePolicy.SetRoles(identity, []);
        Assert.True(ScimRolePolicy.Apply(options, identity));
        Assert.True(user.HasPermission(PermissionKind.EnableContentDeletion));
        identity.Groups.Clear();
        ScimRolePolicy.Apply(options, identity);
        Assert.True(user.HasPermission(PermissionKind.EnableContentDeletion));
        Assert.False(user.HasPermission(PermissionKind.EnableRemoteAccess));
        Assert.Equal("{}", identity.PermissionBaselineJson);
    }

    [Fact]
    public void NamesAndUntrustedDirectRolesDoNotGrantAccess()
    {
        var options = Options();
        var identity = Account();
        identity.Groups.Add(ScimGroups.Create("inbound", "different", "team"));
        ScimRolePolicy.SetRoles(identity, [new("editor"), new("Administrator")]);
        Assert.False(ScimRolePolicy.Apply(options, identity));
        Assert.False(identity.User.HasPermission(PermissionKind.IsAdministrator));
        Assert.False(identity.User.HasPermission(PermissionKind.EnableContentDeletion));
        identity.Groups.Add(ScimGroups.Create("inbound", "team", "Renamed"));
        Assert.True(ScimRolePolicy.Apply(options, identity));
        Assert.True(identity.User.HasPermission(PermissionKind.EnableContentDeletion));
        Assert.True(ScimRolePolicy.Apply(options, identity, deprovision: true));
        Assert.False(identity.User.HasPermission(PermissionKind.EnableContentDeletion));
    }

    [Fact]
    public void SourceAndIdentifierMustMatchAndGroupSyncMustBeEnabled()
    {
        var options = Options();
        var identity = Account();
        identity.Directory = "https://directory.example/v2";
        identity.Groups.Add(ScimGroups.Create(identity.Directory, "team", "Writers"));
        options.SyncGroups = true;
        Assert.False(ScimRolePolicy.Apply(options, identity));
        options.GroupMappings[0].Source = "directory";
        options.GroupMappings[0].GroupId = "TEAM";
        Assert.False(ScimRolePolicy.Apply(options, identity));
        options.GroupMappings[0].GroupId = "team";
        Assert.True(ScimRolePolicy.Apply(options, identity));
        Assert.True(identity.User.HasPermission(PermissionKind.EnableContentDeletion));
        options.SyncGroups = false;
        Assert.True(ScimRolePolicy.Apply(options, identity));
        Assert.False(identity.User.HasPermission(PermissionKind.EnableContentDeletion));
    }

    [Fact]
    public void RemovingConfigurationRestoresDefaultsWithoutDiscardingAssignments()
    {
        var options = Options();
        var identity = Account();
        options.RoleMappings[1].Permissions.Add("EnableContentDownloading", false);
        ScimRolePolicy.SetRoles(identity, [new("restricted")]);
        Assert.True(ScimRolePolicy.Apply(options, identity));
        Assert.False(identity.User.HasPermission(PermissionKind.EnableContentDownloading));
        Assert.True(ScimRolePolicy.Apply(new ScimOptions(), identity));
        Assert.True(identity.User.HasPermission(PermissionKind.EnableContentDownloading));
        Assert.Equal("restricted", Assert.Single(ScimRolePolicy.DirectRoles(identity)));
        Assert.True(ScimRolePolicy.Apply(options, identity));
        Assert.False(identity.User.HasPermission(PermissionKind.EnableContentDownloading));
    }

    [Fact]
    public void ProtectedAdministratorCannotBeModified()
    {
        var identity = Account();
        identity.User.SetPermission(PermissionKind.IsAdministrator, true);
        identity.Groups.Add(ScimGroups.Create("inbound", "team", "Editors"));
        Assert.False(ScimRolePolicy.Apply(Options(), identity));
        Assert.False(identity.User.HasPermission(PermissionKind.EnableContentDeletion));
    }

    private static ScimIdentity Account()
    {
        var user = new User("test", "local", "local");
        user.AddDefaultPermissions();
        return new ScimIdentity { User = user, Directory = "inbound" };
    }

    private static ScimOptions Options() => new()
    {
        Enabled = true,
        ProvisioningToken = new string('x', 40),
        RoleMappings =
        [
            new() { Role = "editor", Permissions = { ["EnableContentDeletion"] = true } },
            new() { Role = "restricted", DirectSources = ["inbound"], Permissions = { ["EnableContentDeletion"] = false } }
        ],
        GroupMappings = [new() { Source = "inbound", GroupId = "team", Roles = ["editor"] }]
    };
}
