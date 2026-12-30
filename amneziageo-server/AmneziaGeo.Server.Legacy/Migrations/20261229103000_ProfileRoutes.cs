using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AmneziaGeo.Server.Dal.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261229103000_ProfileRoutes")]
public sealed class ProfileRoutes : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            ALTER TABLE PersonalOwners ADD COLUMN RoutesOnDemand INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE Templates ADD COLUMN RoutesOnDemand INTEGER NOT NULL DEFAULT 0;
            CREATE TABLE ProfileRouteVersions (
                Id TEXT NOT NULL PRIMARY KEY,
                Revision TEXT NOT NULL,
                Updated INTEGER NOT NULL);
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP TABLE ProfileRouteVersions;
            ALTER TABLE Templates DROP COLUMN RoutesOnDemand;
            ALTER TABLE PersonalOwners DROP COLUMN RoutesOnDemand;
            """);
    }
}
