using System.Text.Json;
using Jellyfin.Api.Scim;
using Xunit;

namespace Jellyfin.Api.Tests.Auth;

public sealed class KeycloakPatchTests
{
    [Fact]
    public void ProfileFieldsDoNotPreventDisablingAnAccount()
    {
        var user = new ScimUser { ExternalId = "subject", Active = true };
        var text = JsonSerializer.SerializeToElement("changed");
        var patch = new ScimPatch([
            new("replace", "name.givenName", text),
            new("replace", "name.familyName", text),
            new("replace", "emails[primary eq true].value", text),
            new("replace", "active", JsonSerializer.SerializeToElement(false))
        ]);
        Assert.True(patch.TryApply(user));
        Assert.False(user.Active);
        Assert.False(new ScimPatch([new("replace", "externalId", text)]).TryApply(user));
        Assert.False(new ScimPatch([new("replace", "password", text)]).TryApply(user));
    }
}
