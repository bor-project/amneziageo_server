using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AmneziaGeo.Server.Dal.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261230220000_ProfileAdmissions")]
public sealed class ProfileAdmissions : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TABLE "ProfileAdmissions" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_ProfileAdmissions" PRIMARY KEY,
                "TemplateId" INTEGER NULL REFERENCES "Templates" ("Id") ON DELETE CASCADE,
                "DefaultSlot" INTEGER NULL,
                "ClientId" INTEGER NULL REFERENCES "Clients" ("Id") ON DELETE CASCADE,
                "XrayId" TEXT NULL REFERENCES "XrayConfigurations" ("Id") ON DELETE CASCADE,
                "PersonalId" TEXT NULL REFERENCES "PersonalProfiles" ("Id") ON DELETE CASCADE,
                "BindDevice" INTEGER NULL,
                "AmneziaGeoOnly" INTEGER NULL,
                "Revision" TEXT NOT NULL,
                "DeviceHash" TEXT NULL,
                "XrayDeviceHash" TEXT NULL,
                "ProtectedSecret" TEXT NULL,
                "ActiveFlags" INTEGER NOT NULL,
                "Pending" INTEGER NOT NULL,
                CONSTRAINT "CK_ProfileAdmission_Target" CHECK (
                    ("TemplateId" IS NOT NULL) + ("DefaultSlot" IS NOT NULL) + ("ClientId" IS NOT NULL) +
                    ("XrayId" IS NOT NULL) + ("PersonalId" IS NOT NULL) = 1 AND ("DefaultSlot" IS NULL OR "DefaultSlot" = 1))
            );
            CREATE UNIQUE INDEX "IX_ProfileAdmissions_TemplateId" ON "ProfileAdmissions" ("TemplateId");
            CREATE UNIQUE INDEX "IX_ProfileAdmissions_DefaultSlot" ON "ProfileAdmissions" ("DefaultSlot");
            CREATE UNIQUE INDEX "IX_ProfileAdmissions_ClientId" ON "ProfileAdmissions" ("ClientId");
            CREATE UNIQUE INDEX "IX_ProfileAdmissions_XrayId" ON "ProfileAdmissions" ("XrayId");
            CREATE UNIQUE INDEX "IX_ProfileAdmissions_PersonalId" ON "ProfileAdmissions" ("PersonalId");
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable("ProfileAdmissions");
    }
}
