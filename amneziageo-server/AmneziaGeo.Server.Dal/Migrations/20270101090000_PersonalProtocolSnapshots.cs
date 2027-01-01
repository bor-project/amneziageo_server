using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AmneziaGeo.Server.Dal.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20270101090000_PersonalProtocolSnapshots")]
public sealed class PersonalProtocolSnapshots : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>("AwgSnapshot", "PersonalDevices", "TEXT", nullable: true);
        migrationBuilder.AddColumn<string>("XraySnapshot", "PersonalDevices", "TEXT", nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn("AwgSnapshot", "PersonalDevices");
        migrationBuilder.DropColumn("XraySnapshot", "PersonalDevices");
    }
}
