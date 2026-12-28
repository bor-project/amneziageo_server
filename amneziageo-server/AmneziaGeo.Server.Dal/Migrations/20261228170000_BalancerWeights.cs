using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AmneziaGeo.Server.Dal.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261228170000_BalancerWeights")]
public sealed class BalancerWeights : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("ALTER TABLE Balancers ADD COLUMN Weights TEXT NOT NULL DEFAULT '{}';");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TEMP TABLE BalanceRollback (Ready INTEGER NOT NULL CHECK (Ready = 1));
            INSERT INTO BalanceRollback (Ready)
                SELECT NOT EXISTS (SELECT 1 FROM Balancers
                    WHERE Strategy IN ('round-robin', 'sticky-client', 'weighted', 'least-load') OR Weights <> '{}');
            DROP TABLE BalanceRollback;
            ALTER TABLE Balancers DROP COLUMN Weights;
            """);
    }
}
