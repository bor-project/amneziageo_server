using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Dal;

public sealed class ProfileAdmissionEntity
{
    internal const string Check = """
        ("TemplateId" IS NOT NULL) + ("DefaultSlot" IS NOT NULL) + ("ClientId" IS NOT NULL) +
        ("XrayId" IS NOT NULL) + ("PersonalId" IS NOT NULL) = 1 AND ("DefaultSlot" IS NULL OR "DefaultSlot" = 1)
        """;

    public const string Purpose = "AmneziaGeo.ProfileAdmission.v1";

    public Guid Id { get; set; }
    public long? TemplateId { get; set; }
    public int? DefaultSlot { get; set; }
    public long? ClientId { get; set; }
    public Guid? XrayId { get; set; }
    public Guid? PersonalId { get; set; }
    public bool? BindDevice { get; set; }
    public bool? AmneziaGeoOnly { get; set; }
    public Guid Revision { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? DeviceHash { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? XrayDeviceHash { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ProtectedSecret { get; set; }
    public int ActiveFlags { get; set; }
    public bool Pending { get; set; }

    public static IQueryable<Guid> LocalServers(AppDbContext db) =>
        db.Set<FederationIdentityEntity>().Select(row => row.ServerId);

    internal static void Configure(ModelBuilder builder)
    {
        var entity = builder.Entity<ProfileAdmissionEntity>();
        entity.ToTable("ProfileAdmissions", table => table.HasCheckConstraint("CK_ProfileAdmission_Target", Check));
        entity.HasIndex(row => row.TemplateId).IsUnique();
        entity.HasIndex(row => row.DefaultSlot).IsUnique();
        entity.HasIndex(row => row.ClientId).IsUnique();
        entity.HasIndex(row => row.XrayId).IsUnique();
        entity.HasIndex(row => row.PersonalId).IsUnique();
        entity.HasOne<TemplateEntity>().WithMany().HasForeignKey(row => row.TemplateId).OnDelete(DeleteBehavior.Cascade);
        entity.HasOne<ClientEntity>().WithMany().HasForeignKey(row => row.ClientId).OnDelete(DeleteBehavior.Cascade);
        entity.HasOne<XrayConfigurationEntity>().WithMany().HasForeignKey(row => row.XrayId).OnDelete(DeleteBehavior.Cascade);
        entity.HasOne<PersonalProfileEntity>().WithMany().HasForeignKey(row => row.PersonalId).OnDelete(DeleteBehavior.Cascade);
    }
}
