using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AmneziaGeo.Server.Dal.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261228120000_BalanceLimits")]
public sealed class BalanceLimits : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TABLE BalanceSettings (
                Id INTEGER NOT NULL PRIMARY KEY CHECK (Id = 1),
                MaxMembers INTEGER NOT NULL CHECK (MaxMembers > 0)
            );
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("DROP TABLE BalanceSettings;");
    }
}
