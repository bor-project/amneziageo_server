using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AmneziaGeo.Server.Dal.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261228130000_PersonalSubscriptions")]
public sealed class PersonalSubscriptions : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "SubscriptionNameTemplate",
            table: "Panel",
            type: "TEXT",
            maxLength: 128,
            nullable: false,
            defaultValue: "{HOST}-{CLIENT}");

        migrationBuilder.CreateTable(
            name: "PersonalOwners",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                Name = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                TemplateId = table.Column<long>(type: "INTEGER", nullable: true),
                Enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                DeviceLimit = table.Column<int>(type: "INTEGER", nullable: false),
                Revision = table.Column<long>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_PersonalOwners", x => x.Id);
                table.CheckConstraint("CK_PersonalOwners_DeviceLimit", "DeviceLimit >= 0");
                table.ForeignKey(
                    name: "FK_PersonalOwners_Templates_TemplateId",
                    column: x => x.TemplateId,
                    principalTable: "Templates",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "PersonalTemplateTargets",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                TemplateId = table.Column<long>(type: "INTEGER", nullable: true),
                ServerId = table.Column<Guid>(type: "TEXT", nullable: false),
                Protocol = table.Column<int>(type: "INTEGER", nullable: false),
                InterfaceId = table.Column<string>(type: "TEXT", maxLength: 36, nullable: false),
                Priority = table.Column<int>(type: "INTEGER", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_PersonalTemplateTargets", x => x.Id);
                table.CheckConstraint("CK_PersonalTemplateTargets_Priority", "Priority >= 0");
                table.ForeignKey(
                    name: "FK_PersonalTemplateTargets_Templates_TemplateId",
                    column: x => x.TemplateId,
                    principalTable: "Templates",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "PersonalDevices",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                OwnerId = table.Column<Guid>(type: "TEXT", nullable: false),
                HardwareHash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                LastSeenUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                Name = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                Allowed = table.Column<bool>(type: "INTEGER", nullable: false),
                PublishedRevision = table.Column<long>(type: "INTEGER", nullable: false),
                AppliedRevision = table.Column<long>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_PersonalDevices", x => x.Id);
                table.CheckConstraint("CK_PersonalDevices_Revisions", "AppliedRevision >= 0 AND AppliedRevision <= PublishedRevision");
                table.ForeignKey(
                    name: "FK_PersonalDevices_PersonalOwners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "PersonalOwners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "PersonalOverrides",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "TEXT", nullable: false),
                ServerId = table.Column<Guid>(type: "TEXT", nullable: false),
                Protocol = table.Column<int>(type: "INTEGER", nullable: false),
                InterfaceId = table.Column<string>(type: "TEXT", maxLength: 36, nullable: false),
                Excluded = table.Column<bool>(type: "INTEGER", nullable: false),
                Priority = table.Column<int>(type: "INTEGER", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_PersonalOverrides", x => new { x.OwnerId, x.ServerId, x.Protocol, x.InterfaceId });
                table.CheckConstraint("CK_PersonalOverrides_Priority", "Priority IS NULL OR (Priority >= 0 AND Excluded = 0)");
                table.ForeignKey(
                    name: "FK_PersonalOverrides_PersonalOwners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "PersonalOwners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "PersonalSubscriptions",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                OwnerId = table.Column<Guid>(type: "TEXT", nullable: false),
                TokenHash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                ProtectedToken = table.Column<string>(type: "TEXT", nullable: false),
                Published = table.Column<bool>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_PersonalSubscriptions", x => x.Id);
                table.ForeignKey(
                    name: "FK_PersonalSubscriptions_PersonalOwners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "PersonalOwners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "PersonalProfiles",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                DeviceId = table.Column<Guid>(type: "TEXT", nullable: false),
                ServerId = table.Column<Guid>(type: "TEXT", nullable: false),
                Protocol = table.Column<int>(type: "INTEGER", nullable: false),
                InterfaceId = table.Column<string>(type: "TEXT", maxLength: 36, nullable: false),
                Priority = table.Column<int>(type: "INTEGER", nullable: true),
                Generation = table.Column<long>(type: "INTEGER", nullable: false),
                PendingAction = table.Column<int>(type: "INTEGER", nullable: false),
                Allowed = table.Column<bool>(type: "INTEGER", nullable: false),
                Provisioned = table.Column<bool>(type: "INTEGER", nullable: false),
                BindingId = table.Column<string>(type: "TEXT", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_PersonalProfiles", x => x.Id);
                table.CheckConstraint("CK_PersonalProfiles_Binding", "Provisioned = 0 OR length(coalesce(BindingId, '')) > 0");
                table.CheckConstraint("CK_PersonalProfiles_Generation", "Generation > 0");
                table.CheckConstraint("CK_PersonalProfiles_Priority", "Priority >= 0");
                table.ForeignKey(
                    name: "FK_PersonalProfiles_PersonalDevices_DeviceId",
                    column: x => x.DeviceId,
                    principalTable: "PersonalDevices",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "IX_PersonalDevices_OwnerId_HardwareHash",
            table: "PersonalDevices",
            columns: new[] { "OwnerId", "HardwareHash" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_PersonalOwners_TemplateId",
            table: "PersonalOwners",
            column: "TemplateId");

        migrationBuilder.CreateIndex(
            name: "IX_PersonalProfiles_DeviceId_ServerId_Protocol_InterfaceId",
            table: "PersonalProfiles",
            columns: new[] { "DeviceId", "ServerId", "Protocol", "InterfaceId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_PersonalProfiles_ServerId_Protocol_BindingId",
            table: "PersonalProfiles",
            columns: new[] { "ServerId", "Protocol", "BindingId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_PersonalSubscriptions_OwnerId",
            table: "PersonalSubscriptions",
            column: "OwnerId",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_PersonalSubscriptions_TokenHash",
            table: "PersonalSubscriptions",
            column: "TokenHash",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_PersonalTemplateTargets_ServerId_Protocol_InterfaceId",
            table: "PersonalTemplateTargets",
            columns: new[] { "ServerId", "Protocol", "InterfaceId" },
            unique: true,
            filter: "TemplateId IS NULL");

        migrationBuilder.CreateIndex(
            name: "IX_PersonalTemplateTargets_TemplateId_ServerId_Protocol_InterfaceId",
            table: "PersonalTemplateTargets",
            columns: new[] { "TemplateId", "ServerId", "Protocol", "InterfaceId" },
            unique: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TEMP TABLE PersonalRollback (Ready INTEGER NOT NULL CHECK (Ready = 1));
            INSERT INTO PersonalRollback (Ready)
                SELECT NOT EXISTS (SELECT 1 FROM PersonalOwners)
                    AND NOT EXISTS (SELECT 1 FROM PersonalTemplateTargets);
            DROP TABLE PersonalRollback;
            """);

        migrationBuilder.DropTable(
            name: "PersonalOverrides");

        migrationBuilder.DropTable(
            name: "PersonalProfiles");

        migrationBuilder.DropTable(
            name: "PersonalSubscriptions");

        migrationBuilder.DropTable(
            name: "PersonalTemplateTargets");

        migrationBuilder.DropTable(
            name: "PersonalDevices");

        migrationBuilder.DropTable(
            name: "PersonalOwners");

        migrationBuilder.Sql("ALTER TABLE Panel DROP COLUMN SubscriptionNameTemplate;");
    }
}
