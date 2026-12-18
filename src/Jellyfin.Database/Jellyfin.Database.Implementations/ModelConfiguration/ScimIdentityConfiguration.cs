using Jellyfin.Database.Implementations.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Jellyfin.Database.Implementations.ModelConfiguration;

/// <summary>Stores SCIM membership separately from local Jellyfin users.</summary>
public class ScimIdentityConfiguration : IEntityTypeConfiguration<ScimIdentity>
{
    /// <inheritdoc/>
    public void Configure(EntityTypeBuilder<ScimIdentity> builder)
    {
        builder.Property(i => i.RolesJson).HasDefaultValue("[]");
        builder.Property(i => i.PermissionBaselineJson).HasDefaultValue("{}");
        builder.HasMany(i => i.Groups)
            .WithMany(g => g.Members)
            .UsingEntity(
                "ScimGroupMembers",
                right => right.HasOne(typeof(ScimGroup)).WithMany().HasForeignKey("GroupId"),
                left => left.HasOne(typeof(ScimIdentity)).WithMany().HasForeignKey("UserId"));
    }
}
