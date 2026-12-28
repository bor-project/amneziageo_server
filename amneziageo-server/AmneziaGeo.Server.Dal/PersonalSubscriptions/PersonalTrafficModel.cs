using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Dal;

public sealed class ProfileTrafficEntity
{
    public Guid Id { get; set; }
    public Guid OwnerId { get; set; }
    public Guid DeviceId { get; set; }
    public Guid ServerId { get; set; }
    public string Protocol { get; set; } = string.Empty;
    public string InterfaceId { get; set; } = string.Empty;
    public string DeviceName { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public long SeenUpload { get; set; }
    public long SeenDownload { get; set; }
    public long Updated { get; set; }
    public long Applied { get; set; }
    public string Plan { get; set; } = string.Empty;
    public string Error { get; set; } = string.Empty;
}

public sealed class ProfileDayEntity
{
    public Guid ProfileId { get; set; }
    public int Day { get; set; }
    public long Upload { get; set; }
    public long Download { get; set; }
    public long Revision { get; set; }
}

public sealed class PersonalLimitEntity
{
    public Guid OwnerId { get; set; }
    public string Scope { get; set; } = string.Empty;
    public Guid SubjectId { get; set; }
    public long Stamp { get; set; }
    public string Settings { get; set; } = string.Empty;
    public long Baseline { get; set; }
    public int ResetDay { get; set; }
}

public sealed class TrafficGrantEntity
{
    public Guid OwnerId { get; set; }
    public Guid ProfileId { get; set; }
    public long Sequence { get; set; }
    public long Acknowledged { get; set; }
    public string Command { get; set; } = string.Empty;
    public string Confirmed { get; set; } = string.Empty;
    public long Report { get; set; }
}

internal static class PersonalTrafficModel
{
    internal static void Configure(ModelBuilder builder)
    {
        builder.Entity<ProfileTrafficEntity>(entity =>
        {
            entity.ToTable("ProfileTraffic");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).ValueGeneratedNever();
            entity.HasIndex(row => row.OwnerId);
        });

        builder.Entity<ProfileDayEntity>(entity =>
        {
            entity.ToTable("ProfileDays");
            entity.HasKey(row => new { row.ProfileId, row.Day });
        });

        builder.Entity<PersonalLimitEntity>(entity =>
        {
            entity.ToTable("PersonalTrafficRules");
            entity.HasKey(row => new { row.OwnerId, row.Scope, row.SubjectId });
        });

        builder.Entity<TrafficGrantEntity>(entity =>
        {
            entity.ToTable("TrafficGrants");
            entity.HasKey(row => new { row.OwnerId, row.ProfileId });
        });
    }
}
