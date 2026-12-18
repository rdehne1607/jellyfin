using System;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Data.Events.Users;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Library;
using Microsoft.EntityFrameworkCore;

namespace Jellyfin.Server.Implementations.Users;

public partial class UserManager
{
    /// <inheritdoc />
    public async Task<bool> SaveScimUserAsync(ScimIdentity identity, string name, bool? active, ScimOperation operation, Action<ScimIdentity> applyRoles, CancellationToken cancellationToken)
    {
        ThrowIfInvalidUsername(name);
        if (name.Length > 255 || name.Any(char.IsControl))
        {
            throw new ArgumentException("Invalid Jellyfin username.", nameof(name));
        }

        var create = identity.UserId.Equals(Guid.Empty);
        if (operation == ScimOperation.Deprovision && (create || active != false))
        {
            throw new ArgumentException("Deprovisioning requires an existing account and inactive status.", nameof(operation));
        }

        var normalized = name.ToUpperInvariant();
        User user;
        using (await _userLock.LockAsync(identity.UserId).ConfigureAwait(false))
        {
            var db = await _dbProvider.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            await using (db.ConfigureAwait(false))
            {
                if (await db.Users.AnyAsync(u => u.NormalizedUsername == normalized && !u.Id.Equals(identity.UserId), cancellationToken).ConfigureAwait(false))
                {
                    throw new ScimConflictException();
                }

                if (create)
                {
                    if (operation == ScimOperation.Preview)
                    {
                        return true;
                    }

                    user = await CreateUserInternalAsync(name, db).ConfigureAwait(false);
                    // The local provider treats a null hash as permission to sign in with an empty password.
                    await _defaultAuthenticationProvider.ChangePassword(user, Convert.ToHexString(RandomNumberGenerator.GetBytes(32))).ConfigureAwait(false);
                    identity.User = user;
                    identity.UserId = user.Id;
                    db.ScimIdentities.Add(identity);
                }
                else
                {
                    var binding = await db.ScimIdentities.Include(i => i.Groups).SingleOrDefaultAsync(i => i.UserId.Equals(identity.UserId), cancellationToken).ConfigureAwait(false);
                    if (binding is null || binding.Directory != identity.Directory || binding.ExternalId != identity.ExternalId)
                    {
                        throw new ScimConflictException();
                    }

                    user = await UserQuery(db).AsTracking().SingleAsync(u => u.Id.Equals(identity.UserId), cancellationToken).ConfigureAwait(false);
                    if (user.HasPermission(PermissionKind.IsAdministrator))
                    {
                        throw new UnauthorizedAccessException("SCIM cannot manage administrators.");
                    }

                    binding.RolesJson = identity.RolesJson;
                    identity = binding;
                    user.Username = name;
                    user.NormalizedUsername = normalized;
                }

                var disabled = user.HasPermission(PermissionKind.IsDisabled);
                if (active == false && !disabled)
                {
                    user.SetPermission(PermissionKind.IsDisabled, true);
                    identity.DisabledByScim = true;
                }
                else if (active == true && identity.DisabledByScim)
                {
                    // Never unlock an account disabled independently by Jellyfin.
                    user.SetPermission(PermissionKind.IsDisabled, false);
                    identity.DisabledByScim = false;
                }

                applyRoles(identity);
                if (operation == ScimOperation.Deprovision)
                {
                    db.ScimIdentities.Remove(identity);
                }

                if (!db.ChangeTracker.HasChanges())
                {
                    return false;
                }

                if (operation == ScimOperation.Preview)
                {
                    return true;
                }

                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        if (create)
        {
            await _eventManager.PublishAsync(new UserCreatedEventArgs(user)).ConfigureAwait(false);
        }
        else
        {
            await PublishScimUpdateAsync(user).ConfigureAwait(false);
        }

        return true;
    }

    /// <inheritdoc />
    public Task NotifyScimPermissionsChangedAsync(Guid userId)
        => GetUserById(userId) is { } user ? PublishScimUpdateAsync(user) : Task.CompletedTask;

    private async Task PublishScimUpdateAsync(User user)
    {
        var args = new UserUpdatedEventArgs(user);
        await _eventManager.PublishAsync(args).ConfigureAwait(false);
        OnUserUpdated?.Invoke(this, args);
    }
}
