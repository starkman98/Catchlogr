using Catchlogr.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Catchlogr.Infrastructure.Persistence.Configurations;

public class CatchConfiguration : IEntityTypeConfiguration<Catch>
{
    public void Configure(EntityTypeBuilder<Catch> builder)
    {
        builder.HasIndex(x => new { x.CreateUserId, x.ClientCreateId })
            .IsUnique()
            .HasDatabaseName("UX_Catch_Create");

        builder.HasKey(c => c.Id);
        builder.HasOne<CustomSpecies>().WithMany().HasForeignKey(c => c.CustomSpeciesId)
            .OnDelete(DeleteBehavior.Restrict);
        builder.ToTable(t => t.HasCheckConstraint("CK_Catch_Species",
            "\"SpeciesId\" IS NULL OR \"CustomSpeciesId\" IS NULL"));

        builder.HasOne<FishingTrip>()
            .WithMany(t => t.Catches)
            .HasForeignKey(c => c.TripId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.Property(c => c.Species)
            .IsRequired()
            .HasMaxLength(100);

        builder.Property(c => c.SpeciesId).HasMaxLength(200);

        builder.Property(c => c.Note)
            .HasMaxLength(2000);

        builder.ToTable(t => t.HasCheckConstraint("CK_Catch_Timing",
            """("CaughtAt" IS NULL) <> ("TimingJson" IS NULL)"""));

        builder.Property(c => c.LastModified)
            .HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

        builder.HasIndex(c => c.LastModified);

        builder.OwnsOne(c => c.Bait, bait =>
        {
            bait.Property(b => b.Name).HasMaxLength(100);
            bait.Property(b => b.Color).HasMaxLength(50);
        });
    }
}