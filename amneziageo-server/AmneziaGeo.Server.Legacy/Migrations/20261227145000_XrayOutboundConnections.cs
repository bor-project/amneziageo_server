using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AmneziaGeo.Server.Dal.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261227145000_XrayOutboundConnections")]
public sealed class XrayOutboundConnections : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            ALTER TABLE Outbounds ADD COLUMN XrayPeer TEXT NULL;
            ALTER TABLE Outbounds ADD COLUMN XrayPeerLink TEXT NOT NULL DEFAULT '';
            ALTER TABLE Outbounds ADD COLUMN XrayCredential TEXT NOT NULL DEFAULT '';
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            ALTER TABLE Outbounds DROP COLUMN XrayCredential;
            ALTER TABLE Outbounds DROP COLUMN XrayPeerLink;
            ALTER TABLE Outbounds DROP COLUMN XrayPeer;
            """);
    }
}
