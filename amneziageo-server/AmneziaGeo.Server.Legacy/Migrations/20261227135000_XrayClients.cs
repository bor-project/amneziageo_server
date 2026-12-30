using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AmneziaGeo.Server.Dal.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261227135000_XrayClients")]
public sealed class XrayClients : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TABLE XrayClients (
                Id TEXT NOT NULL PRIMARY KEY,
                PanelId TEXT NOT NULL,
                ProviderEmail TEXT NOT NULL COLLATE NOCASE,
                Name TEXT NOT NULL,
                SubscriptionId TEXT NOT NULL,
                Credential TEXT NOT NULL
            );
            CREATE UNIQUE INDEX IX_XrayClients_PanelId_ProviderEmail ON XrayClients(PanelId, ProviderEmail);
            CREATE INDEX IX_XrayClients_SubscriptionId ON XrayClients(SubscriptionId);
            INSERT INTO XrayClients (Id, PanelId, ProviderEmail, Name, SubscriptionId, Credential)
                SELECT c.Id, i.PanelId, 'ag-' || lower(replace(c.Id, '-', '')), c.Name, c.SubscriptionId, c.Credential
                FROM XrayConfigurations c JOIN XrayInterfaces i ON c.InterfaceId = i.Id;

            CREATE TABLE XrayConfigurationBindings (
                Id TEXT NOT NULL PRIMARY KEY,
                InterfaceId TEXT NOT NULL REFERENCES XrayInterfaces (Id) ON DELETE RESTRICT,
                ClientId TEXT NOT NULL REFERENCES XrayClients (Id) ON DELETE RESTRICT,
                Ready INTEGER NOT NULL
            );
            INSERT INTO XrayConfigurationBindings (Id, InterfaceId, ClientId, Ready)
                SELECT Id, InterfaceId, Id, Ready FROM XrayConfigurations;
            DROP TABLE XrayConfigurations;
            ALTER TABLE XrayConfigurationBindings RENAME TO XrayConfigurations;
            CREATE INDEX IX_XrayConfigurations_InterfaceId ON XrayConfigurations(InterfaceId);
            CREATE UNIQUE INDEX IX_XrayConfigurations_ClientId_InterfaceId ON XrayConfigurations(ClientId, InterfaceId);
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TEMP TABLE XrayDowngradeGuard (Supported INTEGER NOT NULL CHECK (Supported = 1));
            INSERT INTO XrayDowngradeGuard (Supported)
                SELECT NOT EXISTS (
                    SELECT 1 FROM XrayClients c
                    LEFT JOIN XrayConfigurations b ON b.ClientId = c.Id
                    WHERE b.Id IS NULL OR b.Id <> c.Id OR
                          c.ProviderEmail <> 'ag-' || lower(replace(c.Id, '-', ''))
                );
            DROP TABLE XrayDowngradeGuard;

            CREATE TABLE XrayLegacyConfigurations (
                Id TEXT NOT NULL PRIMARY KEY,
                InterfaceId TEXT NOT NULL REFERENCES XrayInterfaces (Id) ON DELETE RESTRICT,
                Name TEXT NOT NULL,
                SubscriptionId TEXT NOT NULL,
                Credential TEXT NOT NULL,
                Ready INTEGER NOT NULL
            );
            INSERT INTO XrayLegacyConfigurations (Id, InterfaceId, Name, SubscriptionId, Credential, Ready)
                SELECT b.Id, b.InterfaceId, c.Name, c.SubscriptionId, c.Credential, b.Ready
                FROM XrayConfigurations b JOIN XrayClients c ON b.ClientId = c.Id;
            DROP TABLE XrayConfigurations;
            DROP TABLE XrayClients;
            ALTER TABLE XrayLegacyConfigurations RENAME TO XrayConfigurations;
            CREATE INDEX IX_XrayConfigurations_InterfaceId ON XrayConfigurations(InterfaceId);
            CREATE INDEX IX_XrayConfigurations_SubscriptionId ON XrayConfigurations(SubscriptionId);
            """);
    }
}
