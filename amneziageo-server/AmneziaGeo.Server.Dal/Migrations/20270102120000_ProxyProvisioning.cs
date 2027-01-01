using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AmneziaGeo.Server.Dal.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20270102120000_ProxyProvisioning")]
public sealed class ProxyProvisioning : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "ProxyCreateRequests",
            columns: table => new
            {
                RequestId = table.Column<Guid>(type: "TEXT", nullable: false),
                ProxyId = table.Column<long>(type: "INTEGER", nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ProxyCreateRequests", row => row.RequestId);
                table.ForeignKey("FK_ProxyCreateRequests_TransportProxies_ProxyId", row => row.ProxyId,
                    principalTable: "TransportProxies", principalColumn: "Id", onDelete: ReferentialAction.Cascade);
            });
        migrationBuilder.CreateIndex("IX_ProxyCreateRequests_ProxyId", "ProxyCreateRequests", "ProxyId", unique: true);
        migrationBuilder.AddColumn<bool>("RequireToken", "ProxyUdpTargetGrants", "INTEGER", nullable: false, defaultValue: false);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable("ProxyCreateRequests");
        migrationBuilder.DropColumn("RequireToken", "ProxyUdpTargetGrants");
    }
}
