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
                .Where(i => i.Issuer == issuer && i.Subject == subject && !i.DisabledByScim
                    && ((options.CanImport && i.Directory == options.DirectoryUrl)
                        || (options.CanProvision && i.Directory == ScimProvisioner.Inbound)))
                .Select(i => (Guid?)i.UserId)
                .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
