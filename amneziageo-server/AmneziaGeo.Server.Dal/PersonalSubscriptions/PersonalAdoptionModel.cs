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
    internal const string CreateSql = """
        CREATE TABLE PersonalAdoptions (
            Confirmation TEXT PRIMARY KEY NOT NULL,
            Request TEXT NOT NULL,
            OwnerId TEXT NOT NULL,
            DeviceId TEXT NOT NULL,
            LegacyName TEXT NOT NULL,
            LegacyUpload INTEGER NOT NULL,
            LegacyDownload INTEGER NOT NULL);
        CREATE INDEX IX_PersonalAdoptions_OwnerId ON PersonalAdoptions (OwnerId);
        """;

    internal const string DropSql = """
        CREATE TEMP TABLE AdoptionRollback (Ready INTEGER NOT NULL CHECK (Ready = 1));
        INSERT INTO AdoptionRollback (Ready) SELECT NOT EXISTS (SELECT 1 FROM PersonalAdoptions);
        DROP TABLE AdoptionRollback;
        DROP TABLE PersonalAdoptions;
        """;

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
