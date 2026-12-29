using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Dal;

internal static class PersonalModel
{
    public static void Configure(ModelBuilder builder)
    {
        PersonalAdoptionModel.Configure(builder);

        builder.Entity<PersonalOwnerEntity>(entity =>
        {
            entity.Property(o => o.Name).HasMaxLength(128);
            entity.Property(o => o.Revision).IsConcurrencyToken();
            entity.HasOne<TemplateEntity>().WithMany()
                .HasForeignKey(o => o.TemplateId).OnDelete(DeleteBehavior.Restrict);
            entity.ToTable(t => t.HasCheckConstraint("CK_PersonalOwners_DeviceLimit", "DeviceLimit >= 0"));
        });

        builder.Entity<PersonalSubscriptionEntity>(entity =>
        {
            entity.HasOne<PersonalOwnerEntity>().WithOne()
                .HasForeignKey<PersonalSubscriptionEntity>(s => s.OwnerId).OnDelete(DeleteBehavior.Cascade);
            entity.Property(s => s.TokenHash).HasMaxLength(64);
            entity.HasIndex(s => s.TokenHash).IsUnique();
        });

        builder.Entity<PersonalDeviceEntity>(entity =>
        {
            entity.HasOne<PersonalOwnerEntity>().WithMany()
                .HasForeignKey(d => d.OwnerId).OnDelete(DeleteBehavior.Restrict);
            entity.Property(d => d.HardwareHash).HasMaxLength(64);
            entity.Property(d => d.TokenHash).HasMaxLength(64);
            entity.HasIndex(d => d.TokenHash).IsUnique();
            entity.Property(d => d.InstallationHash).HasMaxLength(64);
            entity.Property(d => d.PublishedHash).HasMaxLength(64);
            entity.Property(d => d.PublishedSignature).HasMaxLength(86);
            entity.Property(d => d.Name).HasMaxLength(128);
            entity.HasIndex(d => new { d.OwnerId, d.HardwareHash }).IsUnique();
            entity.HasIndex(d => new { d.OwnerId, d.InstallationHash }).IsUnique();
            entity.ToTable(t => t.HasCheckConstraint(
                "CK_PersonalDevices_Revisions",
                "AppliedRevision >= 0 AND AppliedRevision <= PublishedRevision"));
        });

        builder.Entity<PersonalTemplateTargetEntity>(entity =>
        {
            entity.HasOne<TemplateEntity>().WithMany()
                .HasForeignKey(t => t.TemplateId).OnDelete(DeleteBehavior.Cascade);
            entity.Property(t => t.InterfaceId).HasMaxLength(36);
            entity.HasIndex(t => new { t.TemplateId, t.ServerId, t.Protocol, t.InterfaceId }).IsUnique();
            entity.HasIndex(t => new { t.ServerId, t.Protocol, t.InterfaceId })
                .IsUnique().HasFilter("TemplateId IS NULL");
            entity.ToTable(t => t.HasCheckConstraint("CK_PersonalTemplateTargets_Priority", "Priority >= 0"));
        });

        builder.Entity<PersonalOverrideEntity>(entity =>
        {
            entity.HasKey(o => new { o.OwnerId, o.ServerId, o.Protocol, o.InterfaceId });
            entity.HasOne<PersonalOwnerEntity>().WithMany()
                .HasForeignKey(o => o.OwnerId).OnDelete(DeleteBehavior.Cascade);
            entity.Property(o => o.InterfaceId).HasMaxLength(36);
            entity.ToTable(t => t.HasCheckConstraint(
                "CK_PersonalOverrides_Priority",
                "Priority IS NULL OR (Priority >= 0 AND Excluded = 0)"));
        });

        builder.Entity<PersonalProfileEntity>(entity =>
        {
            entity.HasOne<PersonalDeviceEntity>().WithMany()
                .HasForeignKey(p => p.DeviceId).OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(p => new { p.DeviceId, p.ServerId, p.Protocol, p.InterfaceId }).IsUnique();
            entity.HasIndex(p => new { p.ServerId, p.Protocol, p.BindingId }).IsUnique();
            entity.Property(p => p.InterfaceId).HasMaxLength(36);
            entity.Property(p => p.Name).HasMaxLength(128);
            entity.Property(p => p.Generation).IsConcurrencyToken();
            entity.Property(p => p.PendingAction).IsConcurrencyToken();
            entity.ToTable(t =>
            {
                t.HasCheckConstraint("CK_PersonalProfiles_Priority", "Priority >= 0");
                t.HasCheckConstraint("CK_PersonalProfiles_Generation", "Generation > 0");
                t.HasCheckConstraint("CK_PersonalProfiles_Binding", "Provisioned = 0 OR length(coalesce(BindingId, '')) > 0");
            });
        });
    }
}
