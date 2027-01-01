using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AmneziaGeo.Server.Dal.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20270101180000_ProxyUdpTargetGrants")]
public sealed class ProxyUdpTargetGrants : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "ProxyUdpTargetGrants",
            columns: table => new
            {
                ProxyKey = table.Column<string>(type: "TEXT", nullable: false),
                ProxyId = table.Column<long>(type: "INTEGER", nullable: false),
                PeerId = table.Column<Guid>(type: "TEXT", nullable: false),
                LinkId = table.Column<string>(type: "TEXT", nullable: false),
                Host = table.Column<string>(type: "TEXT", nullable: false),
                Port = table.Column<int>(type: "INTEGER", nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ProxyUdpTargetGrants", row => new
                {
                    row.ProxyKey, row.ProxyId, row.PeerId, row.LinkId, row.Host, row.Port,
                });
                table.ForeignKey("FK_ProxyUdpTargetGrants_FederationPeers_PeerId", row => row.PeerId,
                    principalTable: "FederationPeers", principalColumn: "Id", onDelete: ReferentialAction.Cascade);
            });

        var source = new[] { "PeerId", "LinkId" };
        migrationBuilder.CreateIndex("IX_ProxyUdpTargetGrants_PeerId_LinkId", "ProxyUdpTargetGrants", source);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable("ProxyUdpTargetGrants");
    }
}
