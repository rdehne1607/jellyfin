using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Api.Scim;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Server;

/// <summary>Manual by default. Administrators can configure a schedule in the dashboard.</summary>
public sealed class ScimImportTask(ScimOptions options, ScimProvisioner provisioner, ILogger<ScimImportTask> logger)
    : IScheduledTask, IConfigurableScheduledTask
{
    /// <inheritdoc />
    public string Name => "Import SCIM users";

    /// <inheritdoc />
    public string Description => "Import users, account status, roles and configured groups from the configured SCIM directory.";

    /// <inheritdoc />
    public string Category => "Users";

    /// <inheritdoc />
    public string Key => "ScimUserImport";

    /// <inheritdoc />
    public bool IsHidden => !options.CanImport;

    /// <inheritdoc />
    public bool IsEnabled => options.CanImport;

    /// <inheritdoc />
    public bool IsLogged => true;

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => [];

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        if (!IsEnabled)
        {
            return;
        }

        var result = await provisioner.ImportAsync(false, progress, cancellationToken).ConfigureAwait(false);
        logger.LogInformation("SCIM import created {Created}, updated {Updated}, unchanged {Unchanged}, skipped {Skipped}", result.Created, result.Updated, result.Unchanged, result.Skipped);
        if (options.SyncGroups)
        {
            logger.LogInformation(
                "SCIM groups created {Created}, updated {Updated}, deleted {Deleted}. Memberships added {Added}, removed {Removed}, skipped {Skipped}",
                result.GroupsCreated,
                result.GroupsUpdated,
                result.GroupsDeleted,
                result.MembershipsAdded,
                result.MembershipsRemoved,
                result.MembershipsSkipped);
        }
    }
}
