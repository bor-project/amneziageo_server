using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AmneziaGeo.Server.Dal.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261230090000_ManualAssignments")]
public sealed class ManualAssignments : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            ALTER TABLE PersonalProfiles ADD COLUMN Adopted INTEGER NOT NULL DEFAULT 0;
            UPDATE PersonalProfiles SET Adopted = 1 WHERE LegacyMember IS NOT NULL;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TEMP TABLE ManualAssignmentRollback (Ready INTEGER NOT NULL CHECK (Ready = 1));
            INSERT INTO ManualAssignmentRollback (Ready)
                SELECT NOT EXISTS (SELECT 1 FROM PersonalProfiles WHERE Adopted = 1 AND LegacyMember IS NULL);
            DROP TABLE ManualAssignmentRollback;
            ALTER TABLE PersonalProfiles DROP COLUMN Adopted;
            """);
    }
}
