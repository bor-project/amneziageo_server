using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AmneziaGeo.Server.Dal.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261228160000_PersonalDelegation")]
public sealed class PersonalDelegation : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            ALTER TABLE PersonalProfiles ADD COLUMN RemoteGrantId TEXT NULL;
            ALTER TABLE PersonalProfiles ADD COLUMN WithdrawnThrough INTEGER NULL;
            CREATE TABLE PersonalInterfaceGrants (
                Id TEXT NOT NULL PRIMARY KEY,
                PeerId TEXT NOT NULL REFERENCES FederationPeers(Id) ON DELETE CASCADE,
                LinkId TEXT NOT NULL,
                Protocol INTEGER NOT NULL,
                InterfaceId TEXT NOT NULL
            );
            CREATE UNIQUE INDEX IX_PersonalInterfaceGrants_PeerId_Protocol_InterfaceId
                ON PersonalInterfaceGrants (PeerId, Protocol, InterfaceId);
            CREATE TABLE DelegatedProfiles (
                Id TEXT NOT NULL PRIMARY KEY,
                DeviceId TEXT NOT NULL UNIQUE,
                ServerId TEXT NOT NULL,
                PeerId TEXT NOT NULL,
                LinkId TEXT NOT NULL,
                OriginId TEXT NOT NULL,
                GrantId TEXT NOT NULL,
                Protocol INTEGER NOT NULL,
                InterfaceId TEXT NOT NULL,
                Generation INTEGER NOT NULL CONSTRAINT CK_DelegatedProfiles_Generation CHECK (Generation > 0),
                PendingAction INTEGER NOT NULL,
                Allowed INTEGER NOT NULL,
                Provisioned INTEGER NOT NULL,
                Retiring INTEGER NOT NULL,
                BindingId TEXT NULL,
                CONSTRAINT CK_DelegatedProfiles_Binding CHECK (Provisioned = 0 OR length(coalesce(BindingId, '')) > 0)
            );
            CREATE UNIQUE INDEX IX_DelegatedProfiles_PeerId_LinkId_OriginId
                ON DelegatedProfiles (PeerId, LinkId, OriginId);
            CREATE UNIQUE INDEX IX_DelegatedProfiles_Protocol_BindingId ON DelegatedProfiles (Protocol, BindingId);
            ALTER TABLE XrayClients ADD COLUMN DelegatedDeviceId TEXT NULL
                REFERENCES DelegatedProfiles(DeviceId) ON DELETE RESTRICT
                CONSTRAINT CK_XrayClients_OneDevice CHECK (PersonalDeviceId IS NULL OR DelegatedDeviceId IS NULL);
            CREATE INDEX IX_XrayClients_DelegatedDeviceId ON XrayClients (DelegatedDeviceId);
            CREATE UNIQUE INDEX IX_XrayClients_PanelId_DelegatedDeviceId ON XrayClients (PanelId, DelegatedDeviceId);
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TEMP TABLE DelegationRollback (Ready INTEGER NOT NULL CHECK (Ready = 1));
            INSERT INTO DelegationRollback (Ready)
                SELECT NOT EXISTS (SELECT 1 FROM DelegatedProfiles)
                    AND NOT EXISTS (SELECT 1 FROM PersonalInterfaceGrants)
                    AND NOT EXISTS (SELECT 1 FROM PersonalProfiles WHERE RemoteGrantId IS NOT NULL OR WithdrawnThrough IS NOT NULL);
            DROP TABLE DelegationRollback;
            DROP INDEX IX_XrayClients_PanelId_DelegatedDeviceId;
            DROP INDEX IX_XrayClients_DelegatedDeviceId;
            ALTER TABLE XrayClients DROP COLUMN DelegatedDeviceId;
            DROP TABLE DelegatedProfiles;
            DROP TABLE PersonalInterfaceGrants;
            ALTER TABLE PersonalProfiles DROP COLUMN RemoteGrantId;
            ALTER TABLE PersonalProfiles DROP COLUMN WithdrawnThrough;
            """);
    }
}
