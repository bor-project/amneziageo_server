using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Dal;

public sealed class PersonalAdoptionEntity
{
    public required string Confirmation { get; set; }
    public required string Request { get; set; }
    public Guid OwnerId { get; set; }
    public Guid DeviceId { get; set; }
    public string LegacyName { get; set; } = string.Empty;
    public long LegacyUpload { get; set; }
    public long LegacyDownload { get; set; }
}

internal static class PersonalAdoptionModel
{
    internal static void Configure(ModelBuilder builder)
    {
        builder.Entity<PersonalAdoptionEntity>(entity =>
        {
            entity.ToTable("PersonalAdoptions");
            entity.HasKey(row => row.Confirmation);
            entity.HasIndex(row => row.OwnerId);
        });
    }
}
