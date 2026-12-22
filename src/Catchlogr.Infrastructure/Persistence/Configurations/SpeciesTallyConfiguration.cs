using Catchlogr.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Catchlogr.Infrastructure.Persistence.Configurations;

/// <summary>Retain one stable row across removal and recreation.</summary>
public sealed class SpeciesTallyConfiguration : IEntityTypeConfiguration<SpeciesTally>
{
    /// <inheritdoc/>
    public void Configure(EntityTypeBuilder<SpeciesTally> builder)
    {
        builder.Property(t => t.Id).ValueGeneratedNever();
        builder.Property(t => t.Revision).IsConcurrencyToken();
        builder.Property(t => t.SpeciesId).HasMaxLength(200);
        builder.HasOne<FishingTrip>().WithMany().HasForeignKey(t => t.TripId);
        builder.HasOne<CustomSpecies>().WithMany().HasForeignKey(t => t.CustomSpeciesId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(t => new { t.TripId, t.SpeciesId }).IsUnique();
        builder.HasIndex(t => new { t.TripId, t.CustomSpeciesId }).IsUnique();
        builder.ToTable(t => t.HasCheckConstraint("CK_Tally_Identity",
            "num_nonnulls(\"SpeciesId\", \"CustomSpeciesId\") = 1 AND \"Revision\" > 0"));
    }
}
