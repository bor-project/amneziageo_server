using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AmneziaGeo.Server.Dal.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261228150000_PersonalFeed")]
public sealed class PersonalFeed : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>("PublishedHash", "PersonalDevices", maxLength: 64, nullable: true);
        migrationBuilder.AddColumn<string>("PublishedSignature", "PersonalDevices", maxLength: 86, nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            ALTER TABLE PersonalDevices DROP COLUMN PublishedSignature;
            ALTER TABLE PersonalDevices DROP COLUMN PublishedHash;
            """);
    }
}
