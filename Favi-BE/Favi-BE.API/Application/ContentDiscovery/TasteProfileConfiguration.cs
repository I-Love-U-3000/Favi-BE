using Favi_BE.Modules.ContentDiscovery.Domain.Taste;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Favi_BE.API.Application.ContentDiscovery;

internal sealed class TasteProfileConfiguration : IEntityTypeConfiguration<TasteProfile>
{
    public void Configure(EntityTypeBuilder<TasteProfile> builder)
    {
        builder.ToTable("taste_profiles", t => t.HasCheckConstraint("CK_taste_profiles_version", "\"version\" >= 1"));
        builder.HasKey(p => p.ProfileId);
        builder.Property(p => p.ProfileId).HasColumnName("profile_id").ValueGeneratedNever();
        builder.Property(p => p.Version).HasColumnName("version").IsConcurrencyToken();
        builder.Ignore(p => p.DomainEvents);
        builder.HasOne<Favi_BE.Models.Entities.Profile>().WithMany().HasForeignKey(p => p.ProfileId)
            .OnDelete(DeleteBehavior.Cascade);
        builder.HasMany(p => p.Clusters).WithOne().HasForeignKey("ProfileId").IsRequired()
            .OnDelete(DeleteBehavior.Cascade);
        builder.Navigation(p => p.Clusters).UsePropertyAccessMode(PropertyAccessMode.Field);
    }
}

internal sealed class TasteClusterConfiguration : IEntityTypeConfiguration<TasteCluster>
{
    public void Configure(EntityTypeBuilder<TasteCluster> builder)
    {
        builder.ToTable("taste_clusters", t =>
        {
            t.HasCheckConstraint("CK_taste_clusters_centroid", "array_ndims(centroid) = 1 AND cardinality(centroid) = 512");
            t.HasCheckConstraint("CK_taste_clusters_weight", "weight >= 0 AND weight <= 1");
            t.HasCheckConstraint("CK_taste_clusters_source", "source IN ('onboarding', 'like', 'image', 'keyword')");
        });
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property<Guid>("ProfileId").HasColumnName("profile_id");
        builder.Property(c => c.Centroid).HasField("_centroid").UsePropertyAccessMode(PropertyAccessMode.Field)
            .HasColumnName("centroid").HasColumnType("real[]").IsRequired();
        builder.Property(c => c.Weight).HasColumnName("weight");
        builder.Property(c => c.Locked).HasColumnName("locked");
        builder.Property(c => c.Label).HasColumnName("label").HasMaxLength(40).IsRequired();
        builder.Property(c => c.Source).HasColumnName("source").HasMaxLength(10).IsRequired();
        builder.Property(c => c.UpdatedAt).HasColumnName("updated_at");
    }
}
