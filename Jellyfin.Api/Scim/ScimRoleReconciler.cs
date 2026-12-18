using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;

namespace Jellyfin.Api.Scim;

/// <summary>Reapplies local configuration changes to saved assignments before serving requests.</summary>
public sealed class ScimRoleReconciler(ScimOptions options, IDbContextFactory<JellyfinDbContext> factory) : IHostedService
{
    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var db = await factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using (db.ConfigureAwait(false))
        {
            var candidates = db.ScimIdentities.Where(i =>
                (options.CanProvision && i.Directory == ScimProvisioner.Inbound)
                || (options.CanImport && i.Directory == options.DirectoryUrl));
            if (options.RoleMappings.Length == 0)
            {
                candidates = candidates.Where(i => i.PermissionBaselineJson != "{}");
            }

            var ids = await candidates.Select(i => i.UserId).ToListAsync(cancellationToken).ConfigureAwait(false);
            foreach (var batch in ids.Chunk(500))
            {
                var identities = await db.ScimIdentities.AsSplitQuery()
                    .Include(i => i.Groups).Include(i => i.User).ThenInclude(u => u.Permissions)
                    .Where(i => batch.Contains(i.UserId)).ToListAsync(cancellationToken).ConfigureAwait(false);
                foreach (var identity in identities)
                {
                    ScimRolePolicy.Apply(options, identity);
                }

                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                db.ChangeTracker.Clear();
            }
        }
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
