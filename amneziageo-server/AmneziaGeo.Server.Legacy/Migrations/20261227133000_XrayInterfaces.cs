using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AmneziaGeo.Server.Dal.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261227133000_XrayInterfaces")]
public sealed class XrayInterfaces : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "XrayInterfaces",
            columns: table => new
            {
                Id = table.Column<Guid>(nullable: false),
                PanelId = table.Column<string>(maxLength: 128, nullable: false),
                InboundId = table.Column<int>(nullable: true),
                Tag = table.Column<string>(maxLength: 256, nullable: false),
                Name = table.Column<string>(nullable: false),
                PublishedHost = table.Column<string>(nullable: false),
                PublishedPort = table.Column<int>(nullable: true),
                Managed = table.Column<bool>(nullable: false),
                CreatedHere = table.Column<bool>(nullable: false),
                PendingOperation = table.Column<string>(nullable: true),
                OperationError = table.Column<string>(nullable: true)
            },
            constraints: table => table.PrimaryKey("PK_XrayInterfaces", row => row.Id));
        migrationBuilder.CreateIndex("IX_XrayInterfaces_PanelId_InboundId", "XrayInterfaces", ["PanelId", "InboundId"], unique: true);
        migrationBuilder.CreateIndex("IX_XrayInterfaces_PanelId_Tag", "XrayInterfaces", ["PanelId", "Tag"], unique: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable("XrayInterfaces");
    }
}
