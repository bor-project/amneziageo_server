using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AmneziaGeo.Server.Dal.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261229090000_PersonalDeviceLinks")]
public sealed class PersonalDeviceLinks : Migration
{
    private const string CreateSql = """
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

    private const string DropSql = """
        CREATE TEMP TABLE AdoptionRollback (Ready INTEGER NOT NULL CHECK (Ready = 1));
        INSERT INTO AdoptionRollback (Ready) SELECT NOT EXISTS (SELECT 1 FROM PersonalAdoptions);
        DROP TABLE AdoptionRollback;
        DROP TABLE PersonalAdoptions;
        """;

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            ALTER TABLE PersonalDevices ADD COLUMN TokenHash TEXT NULL;
            ALTER TABLE PersonalDevices ADD COLUMN ProtectedToken TEXT NULL;
            CREATE UNIQUE INDEX IX_PersonalDevices_TokenHash ON PersonalDevices (TokenHash);
            ALTER TABLE PersonalProfiles ADD COLUMN Name TEXT NULL;
            ALTER TABLE PersonalProfiles ADD COLUMN LegacyMember TEXT NULL;
            ALTER TABLE XrayConfigurations ADD COLUMN DisplayName TEXT NULL;
            ALTER TABLE XrayConfigurations ADD COLUMN PreserveProviderEmail INTEGER NOT NULL DEFAULT 0;
            """);
        migrationBuilder.Sql(CreateSql);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(DropSql);
        migrationBuilder.Sql("""
            CREATE TEMP TABLE PersonalLinksRollback (Ready INTEGER NOT NULL CHECK (Ready = 1));
            INSERT INTO PersonalLinksRollback (Ready)
                SELECT NOT EXISTS (SELECT 1 FROM PersonalDevices WHERE TokenHash IS NOT NULL)
                    AND NOT EXISTS (SELECT 1 FROM PersonalProfiles WHERE Name IS NOT NULL OR LegacyMember IS NOT NULL)
                    AND NOT EXISTS (SELECT 1 FROM XrayConfigurations WHERE DisplayName IS NOT NULL);
            DROP TABLE PersonalLinksRollback;
            ALTER TABLE XrayConfigurations DROP COLUMN PreserveProviderEmail;
            ALTER TABLE XrayConfigurations DROP COLUMN DisplayName;
            ALTER TABLE PersonalProfiles DROP COLUMN LegacyMember;
            ALTER TABLE PersonalProfiles DROP COLUMN Name;
            DROP INDEX IX_PersonalDevices_TokenHash;
            ALTER TABLE PersonalDevices DROP COLUMN ProtectedToken;
            ALTER TABLE PersonalDevices DROP COLUMN TokenHash;
            """);
    }
}
