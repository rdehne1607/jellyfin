using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations;
using Microsoft.EntityFrameworkCore;

namespace Jellyfin.Api.Scim;

/// <summary>Resolves only explicitly trusted SCIM identities from the current directory.</summary>
public sealed class ScimSubjectResolver(ScimOptions options, IDbContextFactory<JellyfinDbContext> factory)
{
    internal async Task<string?> SubjectAsync(Guid userId, CancellationToken cancellationToken)
    {
        if (!options.CanProvision || string.IsNullOrEmpty(options.OAuthIssuer))
        {
            return null;
        }

        var db = await factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using (db.ConfigureAwait(false))
        {
            return await db.ScimIdentities.Where(i => i.UserId == userId && !i.DisabledByScim && i.Directory == ScimProvisioner.Inbound
                    && ((i.Issuer == options.OAuthIssuer && i.Subject == i.ExternalId)
                        || (options.SubjectAttribute == "externalId" && i.Issuer == null && i.Subject == null)))
                .Select(i => i.ExternalId).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    internal async Task<Guid?> ResolveAsync(string issuer, string subject, CancellationToken cancellationToken)
    {
        if (!options.Enabled || options.OAuthIssuer != issuer)
        {
            return null;
        }

        var db = await factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using (db.ConfigureAwait(false))
        {
            return await db.ScimIdentities
                .Where(i => !i.DisabledByScim && ((i.Issuer == issuer && i.Subject == subject)
                    || (options.SubjectAttribute == "externalId" && i.Directory == ScimProvisioner.Inbound
                        && i.Issuer == null && i.Subject == null && i.ExternalId == subject))
                    && ((options.CanImport && i.Directory == options.DirectoryUrl)
                        || (options.CanProvision && i.Directory == ScimProvisioner.Inbound)))
                .Select(i => (Guid?)i.UserId)
                .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
