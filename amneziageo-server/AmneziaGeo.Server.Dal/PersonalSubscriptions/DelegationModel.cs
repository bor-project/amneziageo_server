using AmneziaGeo.Server.Core.PersonalSubscriptions;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Dal;

public sealed class InterfaceGrantEntity
{
    public Guid Id { get; set; }
    public Guid PeerId { get; set; }
    public required string LinkId { get; set; }
    public AccessProtocol Protocol { get; set; }
    public required string InterfaceId { get; set; }
}

public sealed class DelegatedProfileEntity : IProfileBinding
{
    public Guid Id { get; set; }
    public Guid DeviceId { get; set; }
    public Guid ServerId { get; set; }
    public Guid PeerId { get; set; }
    public required string LinkId { get; set; }
    public Guid OriginId { get; set; }
    public Guid GrantId { get; set; }
    public AccessProtocol Protocol { get; set; }
    public required string InterfaceId { get; set; }
    public long Generation { get; set; }
    public AssignmentAction PendingAction { get; set; }
    public bool Allowed { get; set; }
    public bool Provisioned { get; set; }
    public bool Retiring { get; set; }
    public string? BindingId { get; set; }
}

internal static class DelegationModel
{
    internal static void Configure(ModelBuilder builder)
    {
        builder.Entity<InterfaceGrantEntity>(entity =>
        {
            entity.ToTable("PersonalInterfaceGrants");
            entity.HasOne<FederationPeerEntity>().WithMany()
                .HasForeignKey(g => g.PeerId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(g => new { g.PeerId, g.Protocol, g.InterfaceId }).IsUnique();
            entity.Property(g => g.InterfaceId).HasMaxLength(36);
        });

        builder.Entity<DelegatedProfileEntity>(entity =>
        {
            entity.ToTable("DelegatedProfiles", table =>
            {
                table.HasCheckConstraint("CK_DelegatedProfiles_Generation", "Generation > 0");
                table.HasCheckConstraint("CK_DelegatedProfiles_Binding", "Provisioned = 0 OR length(coalesce(BindingId, '')) > 0");
            });
            entity.HasAlternateKey(p => p.DeviceId);
            entity.HasIndex(p => new { p.PeerId, p.LinkId, p.OriginId }).IsUnique();
            entity.HasIndex(p => new { p.Protocol, p.BindingId }).IsUnique();
            entity.Property(p => p.InterfaceId).HasMaxLength(36);
            entity.Property(p => p.Generation).IsConcurrencyToken();
            entity.Property(p => p.PendingAction).IsConcurrencyToken();
        });

        builder.Entity<XrayClientEntity>(entity =>
        {
            entity.HasOne<DelegatedProfileEntity>().WithMany()
                .HasPrincipalKey(p => p.DeviceId).HasForeignKey(c => c.DelegatedDeviceId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(c => new { c.PanelId, c.DelegatedDeviceId }).IsUnique();
            entity.ToTable(t => t.HasCheckConstraint(
                "CK_XrayClients_OneDevice", "PersonalDeviceId IS NULL OR DelegatedDeviceId IS NULL"));
        });
    }
}
