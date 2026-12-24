using Catchlogr.Domain.Entities;
using Catchlogr.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Catchlogr.Infrastructure.Persistence.Configurations;

/// <summary>Private names may collide. Only their identity is unique.</summary>
public sealed class CustomSpeciesConfiguration : IEntityTypeConfiguration<CustomSpecies>
{
    /// <inheritdoc/>
    public void Configure(EntityTypeBuilder<CustomSpecies> builder)
    {
        builder.Property(s => s.Id).ValueGeneratedNever();
        builder.Property(s => s.Name).HasMaxLength(100);
        builder.HasOne<ApplicationUser>().WithMany().HasForeignKey(s => s.UserId);
    }
}
