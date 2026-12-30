using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AmneziaGeo.Server.Dal.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261227134000_XrayConfigurations")]
public sealed class XrayConfigurations : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "XrayConfigurations",
            columns: table => new
            {
                Id = table.Column<Guid>(nullable: false),
                InterfaceId = table.Column<Guid>(nullable: false),
                Name = table.Column<string>(maxLength: 64, nullable: false),
                SubscriptionId = table.Column<string>(maxLength: 64, nullable: false),
                Credential = table.Column<string>(nullable: false),
                Ready = table.Column<bool>(nullable: false),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_XrayConfigurations", row => row.Id);
                table.ForeignKey("FK_XrayConfigurations_XrayInterfaces_InterfaceId", row => row.InterfaceId,
                    principalTable: "XrayInterfaces", principalColumn: "Id", onDelete: ReferentialAction.Restrict);
            });
        migrationBuilder.CreateIndex("IX_XrayConfigurations_InterfaceId", "XrayConfigurations", "InterfaceId");
        migrationBuilder.CreateIndex("IX_XrayConfigurations_SubscriptionId", "XrayConfigurations", "SubscriptionId");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable("XrayConfigurations");
    }
}
