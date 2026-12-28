using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AmneziaGeo.Server.Dal.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261228140000_PersonalDeviceAccess")]
public sealed class PersonalDeviceAccess : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            ALTER TABLE PersonalDevices ADD COLUMN InstallationHash TEXT NULL;
            ALTER TABLE PersonalDevices ADD COLUMN Revoked INTEGER NOT NULL DEFAULT 0;
            CREATE UNIQUE INDEX IX_PersonalDevices_OwnerId_InstallationHash
                ON PersonalDevices (OwnerId, InstallationHash);
            ALTER TABLE PersonalProfiles ADD COLUMN Retiring INTEGER NOT NULL DEFAULT 0;
            UPDATE PersonalProfiles SET Retiring = 1 WHERE BindingId IS NOT NULL AND Allowed = 0;
            ALTER TABLE XrayClients ADD COLUMN PersonalDeviceId TEXT NULL REFERENCES PersonalDevices(Id) ON DELETE RESTRICT;
            CREATE INDEX IX_XrayClients_PersonalDeviceId ON XrayClients (PersonalDeviceId);
            CREATE UNIQUE INDEX IX_XrayClients_PanelId_PersonalDeviceId ON XrayClients (PanelId, PersonalDeviceId);
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TEMP TABLE PersonalDeviceRollback (Ready INTEGER NOT NULL CHECK (Ready = 1));
            INSERT INTO PersonalDeviceRollback (Ready)
                SELECT NOT EXISTS (SELECT 1 FROM PersonalDevices WHERE InstallationHash IS NOT NULL OR Revoked = 1)
                    AND NOT EXISTS (SELECT 1 FROM PersonalProfiles WHERE Retiring = 1)
                    AND NOT EXISTS (SELECT 1 FROM XrayClients WHERE PersonalDeviceId IS NOT NULL);
            DROP TABLE PersonalDeviceRollback;
            DROP INDEX IX_XrayClients_PanelId_PersonalDeviceId;
            DROP INDEX IX_XrayClients_PersonalDeviceId;
            ALTER TABLE XrayClients DROP COLUMN PersonalDeviceId;
            ALTER TABLE PersonalProfiles DROP COLUMN Retiring;
            DROP INDEX IX_PersonalDevices_OwnerId_InstallationHash;
            ALTER TABLE PersonalDevices DROP COLUMN Revoked;
            ALTER TABLE PersonalDevices DROP COLUMN InstallationHash;
            """);
    }
}
