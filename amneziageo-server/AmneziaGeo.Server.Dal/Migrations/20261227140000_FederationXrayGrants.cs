using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AmneziaGeo.Server.Dal.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261227140000_FederationXrayGrants")]
public sealed class FederationXrayGrants : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TABLE FederationXrayGrants (
                Id TEXT NOT NULL PRIMARY KEY,
                PeerId TEXT NOT NULL REFERENCES FederationPeers(Id) ON DELETE CASCADE,
                LinkId TEXT NOT NULL,
                Role TEXT NOT NULL,
                PublicOnly INTEGER NOT NULL,
                ClientId TEXT NOT NULL REFERENCES XrayClients(Id) ON DELETE CASCADE,
                MemberId TEXT NULL REFERENCES XrayConfigurations(Id) ON DELETE CASCADE,
                SourceTokenHash BLOB NOT NULL,
                TokenHash BLOB NOT NULL
            );
            CREATE INDEX IX_FederationXrayGrants_PeerId_LinkId_Role_PublicOnly
                ON FederationXrayGrants(PeerId, LinkId, Role, PublicOnly);
            CREATE INDEX IX_FederationXrayGrants_ClientId ON FederationXrayGrants(ClientId);
            CREATE INDEX IX_FederationXrayGrants_MemberId ON FederationXrayGrants(MemberId);
            CREATE UNIQUE INDEX IX_FederationXrayGrants_TokenHash ON FederationXrayGrants(TokenHash);
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "FederationXrayGrants");
    }
}
