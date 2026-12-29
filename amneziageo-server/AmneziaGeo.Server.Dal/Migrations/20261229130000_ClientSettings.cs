using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AmneziaGeo.Server.Dal.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261229130000_ClientSettings")]
public sealed class ClientSettings : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            ALTER TABLE Clients ADD COLUMN ClientSettingsJson TEXT NULL;
            ALTER TABLE XrayConfigurations ADD COLUMN ClientSettingsJson TEXT NULL;
            ALTER TABLE PersonalProfiles ADD COLUMN ClientSettingsJson TEXT NULL;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            ALTER TABLE PersonalProfiles DROP COLUMN ClientSettingsJson;
            ALTER TABLE XrayConfigurations DROP COLUMN ClientSettingsJson;
            ALTER TABLE Clients DROP COLUMN ClientSettingsJson;
            """);
    }
}
