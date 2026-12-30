using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AmneziaGeo.Server.Dal.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration(Id)]
public sealed class Initial : Migration
{
    internal const string Id = "20261230090000_ManualAssignments";

    internal static IReadOnlyList<string> History { get; } = ReadHistory();

    internal static string Script => Read("Initial.sql");

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        var script = Script;
        migrationBuilder.Sql(script);

        var rows = History.SkipLast(1).Select(name => $"('{name}', '10.0.16')");
        var values = string.Join(",\n", rows);
        var history = $"INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES {values};";
        migrationBuilder.Sql(history);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        throw new NotSupportedException("Restore a matching database backup before installing an earlier server.");
    }

    private static string[] ReadHistory()
    {
        var value = Read("History.txt");
        var ids = value.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (ids.Length == 0 || ids[^1] != Id || ids.Any(id => id.Contains('\'')))
        {
            throw new InvalidDataException("Invalid baseline migration list.");
        }

        return ids;
    }

    private static string Read(string file)
    {
        var name = $"AmneziaGeo.Server.Dal.Schema.{file}";
        var assembly = typeof(Initial).Assembly;
        using var stream = assembly.GetManifestResourceStream(name) ?? throw new InvalidDataException(name);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
