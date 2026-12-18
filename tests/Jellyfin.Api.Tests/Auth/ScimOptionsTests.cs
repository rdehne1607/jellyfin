using System;
using Jellyfin.Api.OAuth;
using Jellyfin.Api.Scim;
using Xunit;

namespace Jellyfin.Api.Tests.Auth;

public sealed class ScimOptionsTests
{
    [Theory]
    [InlineData("http://directory.example/v2")]
    [InlineData("https://user:password@directory.example/v2")]
    [InlineData("https://directory.example/v2?access_token=other")]
    [InlineData("https://directory.example/v2#users")]
    public void RejectsUnsafeDirectoryUrls(string url)
    {
        var options = new ScimOptions { Enabled = true, DirectoryUrl = url, DirectoryToken = "read-only" };
        Assert.Throws<InvalidOperationException>(() => options.Validate(new OAuthOptions()));
    }

    [Fact]
    public void InboundAndOutboundCredentialsCannotBeReused()
    {
        var options = new ScimOptions
        {
            Enabled = true,
            DirectoryUrl = "https://directory.example/v2",
            ProvisioningToken = new string('A', 40)
        };
        options.DirectoryToken = options.ProvisioningToken;
        Assert.Throws<InvalidOperationException>(() => options.Validate(new OAuthOptions()));
        options.DirectoryToken = "directory-only";
        options.Validate(new OAuthOptions());
        Assert.True(options.CanImport);
        Assert.True(options.CanProvision);
    }

    [Fact]
    public void AutomaticBindingsRequireExactIssuer()
    {
        var options = new ScimOptions
        {
            Enabled = true,
            OAuthIssuer = "https://id.example/tenant",
            ProvisioningToken = new string('A', 40)
        };
        var oauth = new OAuthOptions { Enabled = true, Issuer = "https://id.example/other" };
        Assert.Throws<InvalidOperationException>(() => options.Validate(oauth));
        oauth.Issuer = options.OAuthIssuer;
        options.Validate(oauth);
        Assert.True(options.CanProvision);
        Assert.False(options.CanImport);
    }

    [Fact]
    public void DisabledByDefault()
    {
        var options = new ScimOptions();
        options.Validate(new OAuthOptions());
        Assert.False(options.CanImport);
        Assert.False(options.CanProvision);
    }
}
