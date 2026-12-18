using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Api.OAuth;
using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.EntityFrameworkCore;

namespace Jellyfin.Api.Scim;

/// <summary>Coordinates directory snapshots, local account ownership and session revocation.</summary>
public sealed class ScimProvisioner(
    ScimOptions options,
    OAuthOptions oauth,
    ScimDirectory directory,
    ScimGroups groups,
    IDbContextFactory<JellyfinDbContext> factory,
    IUserManager users,
    ISessionManager sessions) : IDisposable
{
    internal const string Inbound = "inbound";
    private readonly SemaphoreSlim _import = new(1, 1);

    internal SemaphoreSlim InboundWrites { get; } = new(1, 1);

    /// <summary>Imports the configured upstream users, or previews all changes.</summary>
    /// <param name="dryRun">Whether to validate without modifying accounts.</param>
    /// <param name="progress">Optional task progress reporter.</param>
    /// <param name="cancellationToken">Cancels the operation between records.</param>
    /// <returns>The result for each directory user.</returns>
    public async Task<ScimImportReport> ImportAsync(bool dryRun, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        await _import.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (records, snapshot) = await directory.ReadAsync(cancellationToken).ConfigureAwait(false);
            var report = new ScimImportReport { DryRun = dryRun };
            var duplicates = records.GroupBy(r => r.UserName, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var duplicateSubjects = options.OAuthIssuer.Length > 0 && options.SubjectAttribute == "externalId"
                ? records.GroupBy(r => r.ExternalId, StringComparer.Ordinal)
                    .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.Ordinal)
                : null;
            var operation = dryRun ? ScimOperation.Preview : ScimOperation.Apply;
            var db = await factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                var bindings = await db.ScimIdentities.AsNoTracking()
                    .Where(i => i.Directory == options.DirectoryUrl && i.ExternalId != null)
                    .ToDictionaryAsync(i => i.ExternalId!, StringComparer.Ordinal, cancellationToken).ConfigureAwait(false);
                foreach (var record in records)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var existing = bindings.GetValueOrDefault(record.Id!);
                    var subject = options.SubjectAttribute == "id" ? record.Id : record.ExternalId;
                    var identity = existing ?? NewIdentity(options.DirectoryUrl, record.Id, subject);
                    var originalRoles = identity.RolesJson;
                    string status;
                    try
                    {
                        if (duplicates.Contains(record.UserName) || duplicateSubjects?.Contains(subject) == true
                            || (identity.Subject != null && identity.Subject != subject))
                        {
                            status = "Conflict";
                        }
                        else
                        {
                            ScimRolePolicy.SetRoles(identity, record.Roles);
                            var changed = await SaveAsync(identity, record.UserName, record.Active, operation, cancellationToken).ConfigureAwait(false);
                            if (!changed)
                            {
                                report.Unchanged++;
                                status = "Unchanged";
                            }
                            else if (existing is null)
                            {
                                report.Created++;
                                status = "Created";
                            }
                            else
                            {
                                report.Updated++;
                                status = "Updated";
                            }
                        }
                    }
                    catch (ArgumentException)
                    {
                        status = "InvalidUser";
                    }
                    catch (ScimConflictException)
                    {
                        status = "Conflict";
                    }
                    catch (UnauthorizedAccessException)
                    {
                        status = "ProtectedAdministrator";
                    }

                    // A bad rename or changed subject must not leave a suspended user signed in.
                    if (existing is not null && record.Active == false && status is "Conflict" or "InvalidUser"
                        && users.GetUserById(existing.UserId) is { } current)
                    {
                        try
                        {
                            existing.RolesJson = originalRoles;
                            if (await SaveAsync(existing, current.Username, false, operation, cancellationToken).ConfigureAwait(false))
                            {
                                report.Updated++;
                                status = "DisabledWithConflict";
                            }
                        }
                        catch (UnauthorizedAccessException)
                        {
                            status = "ProtectedAdministrator";
                        }
                    }

                    report.Results.Add(new ScimImportReport.Entry(record.Id, identity.UserId.Equals(Guid.Empty) ? null : identity.UserId, status));
                    progress?.Report((snapshot is null ? 100.0 : 90.0) * report.Results.Count / records.Count);
                }

                if (snapshot is not null)
                {
                    await groups.SyncAsync(db, snapshot, report, cancellationToken).ConfigureAwait(false);
                }

                progress?.Report(100);
            }

            return report;
        }
        finally
        {
            _import.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _import.Dispose();
        InboundWrites.Dispose();
    }

    internal ScimIdentity NewIdentity(string source, string? externalId, string? subject)
        => new()
        {
            Directory = source,
            ExternalId = externalId,
            Issuer = options.OAuthIssuer.Length > 0 ? options.OAuthIssuer : null,
            Subject = options.OAuthIssuer.Length > 0 ? subject : null
        };

    internal async Task<bool> SaveAsync(ScimIdentity identity, string? name, bool? active, ScimOperation operation, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(name) || identity.ExternalId is { Length: > 512 }
            || (identity.ExternalId != null && string.IsNullOrWhiteSpace(identity.ExternalId))
            || (identity.Issuer != null && (string.IsNullOrWhiteSpace(identity.Subject) || identity.Subject.Length > 512)))
        {
            throw new ArgumentException("Missing or invalid SCIM identifier or username.", nameof(identity));
        }

        if (identity.UserId.Equals(Guid.Empty))
        {
            var db = await factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                if ((identity.Subject != null && oauth.Users.Any(u => u.Subject == identity.Subject))
                    || await db.ScimIdentities.AnyAsync(
                        i => (identity.ExternalId != null && i.Directory == identity.Directory && i.ExternalId == identity.ExternalId)
                            || (identity.Subject != null && i.Issuer == identity.Issuer && i.Subject == identity.Subject),
                        cancellationToken).ConfigureAwait(false))
                {
                    throw new ScimConflictException();
                }
            }
        }

        var changed = await users.SaveScimUserAsync(
            identity,
            name,
            active,
            operation,
            binding => ScimRolePolicy.Apply(options, binding, operation == ScimOperation.Deprovision),
            cancellationToken).ConfigureAwait(false);
        if (operation != ScimOperation.Preview && active == false)
        {
            await sessions.RevokeUserTokens(identity.UserId, string.Empty).ConfigureAwait(false);
        }

        return changed;
    }
}
