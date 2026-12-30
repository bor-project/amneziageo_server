using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AmneziaGeo.Server.Dal.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261228180000_PersonalTraffic")]
public sealed class PersonalTraffic : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            ALTER TABLE XrayConfigurations ADD COLUMN Upload INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE XrayConfigurations ADD COLUMN Download INTEGER NOT NULL DEFAULT 0;
            CREATE TABLE ProfileTraffic (
                Id TEXT NOT NULL,
                OwnerId TEXT NOT NULL,
                DeviceId TEXT NOT NULL,
                ServerId TEXT NOT NULL,
                Protocol TEXT NOT NULL,
                InterfaceId TEXT NOT NULL,
                DeviceName TEXT NOT NULL,
                Name TEXT NOT NULL,
                Source TEXT NOT NULL,
                SeenUpload INTEGER NOT NULL,
                SeenDownload INTEGER NOT NULL,
                Updated INTEGER NOT NULL,
                Applied INTEGER NOT NULL,
                Plan TEXT NOT NULL,
                Error TEXT NOT NULL,
                PRIMARY KEY (Id));
            CREATE INDEX IX_ProfileTraffic_OwnerId ON ProfileTraffic (OwnerId);
            CREATE TABLE ProfileDays (
                ProfileId TEXT NOT NULL,
                Day INTEGER NOT NULL,
                Upload INTEGER NOT NULL,
                Download INTEGER NOT NULL,
                Revision INTEGER NOT NULL,
                PRIMARY KEY (ProfileId, Day));
            CREATE TEMP TABLE PersonalAwgHistory AS
                SELECT p.Id, d.OwnerId, p.DeviceId, p.ServerId, p.InterfaceId, d.Name AS DeviceName, p.BindingId
                FROM PersonalProfiles p JOIN PersonalDevices d ON p.DeviceId = d.Id
                WHERE p.Protocol = 0 AND p.RemoteGrantId IS NULL AND p.Provisioned = 1
                UNION ALL
                SELECT p.Id, '00000000-0000-0000-0000-000000000000', p.DeviceId, p.ServerId, p.InterfaceId, '', p.BindingId
                FROM DelegatedProfiles p WHERE p.Protocol = 0 AND p.Provisioned = 1;
            INSERT INTO ProfileTraffic
                (Id, OwnerId, DeviceId, ServerId, Protocol, InterfaceId, DeviceName, Name, Source,
                 SeenUpload, SeenDownload, Updated, Applied, Plan, Error)
                SELECT p.Id, p.OwnerId, p.DeviceId, p.ServerId, 'awg', p.InterfaceId, p.DeviceName, 'awg · ' || p.InterfaceId,
                       t.Generation, t.SeenRx, t.SeenTx, 0, 0, '', ''
                FROM PersonalAwgHistory p JOIN TrafficPeriods t ON CAST(t.ClientId AS TEXT) = p.BindingId
                WHERE t.Period = 'month';
            INSERT INTO ProfileDays (ProfileId, Day, Upload, Download, Revision)
                SELECT p.Id, CAST(julianday(t.Day) - julianday('0001-01-01') AS INTEGER), t.Rx, t.Tx, 1
                FROM PersonalAwgHistory p JOIN Traffic t ON CAST(t.ClientId AS TEXT) = p.BindingId
                JOIN ProfileTraffic a ON a.Id = p.Id;
            DROP TABLE PersonalAwgHistory;
            CREATE TABLE PersonalTrafficRules (
                OwnerId TEXT NOT NULL,
                Scope TEXT NOT NULL,
                SubjectId TEXT NOT NULL,
                Stamp INTEGER NOT NULL,
                Settings TEXT NOT NULL,
                Baseline INTEGER NOT NULL,
                ResetDay INTEGER NOT NULL,
                PRIMARY KEY (OwnerId, Scope, SubjectId));
            CREATE TABLE TrafficGrants (
                OwnerId TEXT NOT NULL,
                ProfileId TEXT NOT NULL,
                Sequence INTEGER NOT NULL,
                Acknowledged INTEGER NOT NULL,
                Command TEXT NOT NULL,
                Confirmed TEXT NOT NULL,
                Report INTEGER NOT NULL,
                PRIMARY KEY (OwnerId, ProfileId));
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TEMP TABLE TrafficRollback (Ready INTEGER NOT NULL CHECK (Ready = 1));
            INSERT INTO TrafficRollback (Ready) SELECT NOT EXISTS (SELECT 1 FROM ProfileDays)
                AND NOT EXISTS (SELECT 1 FROM PersonalTrafficRules) AND NOT EXISTS (SELECT 1 FROM TrafficGrants)
                AND NOT EXISTS (SELECT 1 FROM XrayConfigurations WHERE Upload > 0 OR Download > 0);
            DROP TABLE TrafficRollback;
            DROP TABLE ProfileTraffic;
            DROP TABLE ProfileDays;
            DROP TABLE PersonalTrafficRules;
            DROP TABLE TrafficGrants;
            ALTER TABLE XrayConfigurations DROP COLUMN Upload;
            ALTER TABLE XrayConfigurations DROP COLUMN Download;
            """);
    }
}
