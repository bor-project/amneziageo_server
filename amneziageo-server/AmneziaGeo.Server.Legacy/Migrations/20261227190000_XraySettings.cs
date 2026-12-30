using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AmneziaGeo.Server.Dal.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261227190000_XraySettings")]
public sealed class XraySettings : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            ALTER TABLE XrayCore ADD COLUMN Revision INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE XrayCore ADD COLUMN PanelId TEXT NOT NULL DEFAULT '';
            ALTER TABLE XrayCore ADD COLUMN NextId INTEGER NOT NULL DEFAULT 1;
            ALTER TABLE XrayCore ADD COLUMN RoutingEnabled INTEGER NOT NULL DEFAULT 1;
            ALTER TABLE XrayCore ADD COLUMN RoutingTemplate TEXT NOT NULL DEFAULT '';

            CREATE TABLE XrayInboundSettings (
                InterfaceId TEXT NOT NULL PRIMARY KEY REFERENCES XrayInterfaces(Id) ON DELETE CASCADE,
                Position INTEGER NOT NULL,
                Enabled INTEGER NOT NULL,
                Protocol TEXT NOT NULL,
                Transport TEXT NOT NULL,
                Security TEXT NOT NULL,
                Listen TEXT NOT NULL,
                Port INTEGER NOT NULL,
                Options TEXT NOT NULL,
                HasVariants INTEGER NOT NULL
            );
            CREATE TABLE XrayVariants (
                Id TEXT NOT NULL PRIMARY KEY,
                InterfaceId TEXT NOT NULL REFERENCES XrayInboundSettings(InterfaceId) ON DELETE CASCADE,
                Position INTEGER NOT NULL,
                Options TEXT NOT NULL
            );
            CREATE INDEX IX_XrayVariants_InterfaceId ON XrayVariants(InterfaceId);

            CREATE TABLE XrayClientPolicies (
                ClientId TEXT NOT NULL PRIMARY KEY REFERENCES XrayClients(Id) ON DELETE CASCADE,
                Position INTEGER NOT NULL,
                Enabled INTEGER NOT NULL,
                ExpiryTime INTEGER NOT NULL,
                TrafficLimit INTEGER NOT NULL,
                IpLimit INTEGER NOT NULL,
                "Group" TEXT NOT NULL,
                LimitHwid INTEGER NULL,
                Upload INTEGER NOT NULL,
                Download INTEGER NOT NULL,
                BlockedUntil INTEGER NOT NULL
            );
            CREATE TABLE XrayDevices (
                ClientId TEXT NOT NULL REFERENCES XrayClientPolicies(ClientId) ON DELETE CASCADE,
                DeviceHash TEXT NOT NULL,
                Position INTEGER NOT NULL,
                PRIMARY KEY (ClientId, DeviceHash)
            );
            CREATE TABLE XrayHostGrants (
                ClientId TEXT NOT NULL REFERENCES XrayClientPolicies(ClientId) ON DELETE CASCADE,
                HostId TEXT NOT NULL,
                Position INTEGER NOT NULL,
                InboundId INTEGER NULL,
                PRIMARY KEY (ClientId, HostId)
            );
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TEMP TABLE XraySettingsDowngradeGuard (Supported INTEGER NOT NULL CHECK (Supported = 1));
            INSERT INTO XraySettingsDowngradeGuard (Supported)
                SELECT 0 WHERE EXISTS (
                    SELECT 1 FROM XrayCore WHERE Revision <> 0 OR PanelId <> '' OR NextId <> 1
                        OR RoutingEnabled <> 1 OR RoutingTemplate <> ''
                ) OR EXISTS (SELECT 1 FROM XrayInboundSettings)
                  OR EXISTS (SELECT 1 FROM XrayVariants)
                  OR EXISTS (SELECT 1 FROM XrayClientPolicies)
                  OR EXISTS (SELECT 1 FROM XrayDevices)
                  OR EXISTS (SELECT 1 FROM XrayHostGrants);
            DROP TABLE XraySettingsDowngradeGuard;

            DROP TABLE XrayHostGrants;
            DROP TABLE XrayDevices;
            DROP TABLE XrayClientPolicies;
            DROP TABLE XrayVariants;
            DROP TABLE XrayInboundSettings;
            ALTER TABLE XrayCore DROP COLUMN RoutingTemplate;
            ALTER TABLE XrayCore DROP COLUMN RoutingEnabled;
            ALTER TABLE XrayCore DROP COLUMN NextId;
            ALTER TABLE XrayCore DROP COLUMN PanelId;
            ALTER TABLE XrayCore DROP COLUMN Revision;
            """);
    }
}
