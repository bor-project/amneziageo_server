using System.Text.Json;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Core.Crypto;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Server.Subscriptions;

/// <summary>
/// Stores published subscription versions.
/// </summary>
public sealed class SubscriptionPublications : ISubscriptionSource, IXraySubscriptionSource, ISubscriptionSetSource
{
    private const string Schema = """
        CREATE TABLE IF NOT EXISTS SubscriptionVersions (
            Id TEXT NOT NULL,
            Version INTEGER NOT NULL,
            Publication TEXT NOT NULL,
            PRIMARY KEY (Id, Version)
        ) WITHOUT ROWID;
        """;

    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private const UnixFileMode PrivateDirectory = PrivateFile | UnixFileMode.UserExecute;

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private readonly string _directory;
    private readonly string _file;
    private readonly TimeProvider _clock;

    /// <summary>
    /// ctor
    /// </summary>
    public SubscriptionPublications(string directory, TimeProvider? clock = null)
        : this(directory, "subscriptions.db", clock ?? TimeProvider.System)
    {
    }

    /// <summary>
    /// Opens the configuration publication store.
    /// </summary>
    public static SubscriptionPublications ForConfigs(string directory) => new(directory, "configs.db", TimeProvider.System);

    private SubscriptionPublications(string directory, string fileName, TimeProvider clock)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);

        _directory = Path.GetFullPath(directory);
        _file = Path.Combine(_directory, fileName);
        _clock = clock;
    }

    /// <summary>
    /// Observes commits from the standalone publish command.
    /// </summary>
    public FileSystemWatcher? WatchChanges(SubscriptionChanges changes, ILogger logger)
    {
        var watcher = new FileSystemWatcher();
        try
        {
            watcher.Path = _directory;
            watcher.Filter = Path.GetFileName(_file) + "*";
            watcher.NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName;
            watcher.Changed += Changed;
            watcher.Deleted += Changed;
            watcher.Renamed += Changed;
            watcher.Error += (_, args) =>
            {
                var error = args.GetException();
                logger.LogWarning(error, "A subscription publication may have been missed");
                changes.Published();
            };
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException or ArgumentException)
        {
            watcher.Dispose();
            logger.LogWarning(ex, "Subscription notifications will check for changes on the next request");
            return null;
        }

        void Changed(object sender, FileSystemEventArgs args) => changes.Published();
    }

    /// <summary>
    /// Publishes a new version.
    /// </summary>
    public async Task<bool> PublishAsync(SubscriptionPublication publication, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(publication);
        ct.ThrowIfCancellationRequested();
        Validate(publication);
        var text = JsonSerializer.Serialize(publication, Web);

        Prepare();
        using var connection = Connection();
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await VerifyOwnerStoreAsync(connection, ct).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = Schema;
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        command.CommandText = """
            SELECT Version, Publication FROM SubscriptionVersions WHERE Id = $id ORDER BY Version DESC LIMIT 1;
            """;
        command.Parameters.AddWithValue("$id", publication.Id);
        using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if (await reader.ReadAsync(ct).ConfigureAwait(false) && reader.GetInt64(0) >= publication.Version)
            {
                if (reader.GetInt64(0) == publication.Version && string.Equals(reader.GetString(1), text, StringComparison.Ordinal))
                {
                    return false;
                }

                throw new InvalidDataException("The publication must have a higher version than the current one.");
            }
        }

        command.CommandText = """
            INSERT INTO SubscriptionVersions (Id, Version, Publication) VALUES ($id, $version, $publication);
            """;
        command.Parameters.AddWithValue("$version", publication.Version);
        command.Parameters.AddWithValue("$publication", text);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);

        return true;
    }

    /// <inheritdoc />
    public async Task<ClientFeed?> ReadAsync(string id, string host, CancellationToken ct)
    {
        var publication = await ActiveAsync(id, ct).ConfigureAwait(false);
        return publication is null ? null : Awg(publication);
    }

    /// <inheritdoc />
    public async Task<XraySubscription?> ReadXrayAsync(string id, CancellationToken ct)
    {
        var publication = await ActiveAsync(id, ct).ConfigureAwait(false);
        var now = _clock.GetUtcNow();
        return publication is null ? null : Xray(publication, now);
    }

    /// <inheritdoc />
    public async Task<SubscriptionSet?> ReadSetAsync(string id, string host, CancellationToken ct)
    {
        var publication = await ActiveAsync(id, ct).ConfigureAwait(false);
        if (publication is null)
        {
            return null;
        }

        var now = _clock.GetUtcNow();
        var awg = Awg(publication);
        var xray = Xray(publication, now);
        return new SubscriptionSet(awg, xray, publication.Order);
    }

    private static ClientFeed? Awg(SubscriptionPublication publication)
    {
        if (publication is { Format: SubscriptionPublication.CurrentFormat, Configs.Count: 0 })
        {
            return null;
        }

        var sheets = SubscriptionSet.Ordered(publication.Configs, publication.Order, config => ConfigItems.Id(config.MemberId));
        var links = sheets.Select(config => config.Link).ToArray();
        return new ClientFeed(links, publication.Upload, publication.Download, publication.Total)
        {
            Sheets = sheets,
        };
    }

    private static XraySubscription? Xray(SubscriptionPublication publication, DateTimeOffset now)
    {
        var members = publication.Xray?.Where(member => member.ExpiresAt is null || member.ExpiresAt > now).ToArray();
        if (members is not { Length: > 0 })
        {
            return null;
        }

        var ordered = SubscriptionSet.Ordered(members, publication.Order, member => member.MemberId);
        return new XraySubscription(ordered);
    }

    private async Task<SubscriptionPublication?> ActiveAsync(string id, CancellationToken ct)
    {
        var publication = await ReadPublicationAsync(id, ct).ConfigureAwait(false);
        var now = _clock.GetUtcNow();
        return publication?.IsActive(now) == true ? publication : null;
    }

    /// <inheritdoc />
    public async Task<bool> HasKeyAsync(string id, string publicKey, CancellationToken ct)
    {
        var publication = await ActiveAsync(id, ct).ConfigureAwait(false);
        return publication is not null && publication.PublicKeys.Contains(publicKey, StringComparer.Ordinal);
    }

    /// <summary>
    /// Reads the latest version, including a revocation.
    /// </summary>
    public async Task<SubscriptionPublication?> ReadPublicationAsync(string id, CancellationToken ct)
    {
        if (!ClientRules.IsSubscription(id) || !File.Exists(_file))
        {
            return null;
        }

        CheckPermissions();
        using var connection = Connection();
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await VerifyOwnerStoreAsync(connection, ct).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM sqlite_schema WHERE name = 'SubscriptionVersions' AND type = 'table';";
        if (await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is null)
        {
            return null;
        }

        command.CommandText = """
            SELECT Publication FROM SubscriptionVersions WHERE Id = $id ORDER BY Version DESC LIMIT 1;
            """;
        command.Parameters.AddWithValue("$id", id);
        var text = await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        return text is null ? null : JsonSerializer.Deserialize<SubscriptionPublication>(text, Web);
    }

    public async Task CheckOwnerAsync(CancellationToken ct)
    {
        if (!File.Exists(_file))
        {
            return;
        }

        CheckPermissions();
        using var connection = Connection();
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await VerifyOwnerStoreAsync(connection, ct).ConfigureAwait(false);
    }

    private static async Task VerifyOwnerStoreAsync(SqliteConnection connection, CancellationToken ct)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT 1 FROM sqlite_schema WHERE name NOT LIKE 'sqlite_%' AND type <> 'index'
                AND (name <> 'SubscriptionVersions' OR type <> 'table') LIMIT 1
            """;
        if (await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null)
        {
            throw new InvalidDataException("Unknown publication ownership. Separate local publications from replicas before retrying.");
        }
    }

    private SqliteConnection Connection() => new(new SqliteConnectionStringBuilder
    {
        DataSource = _file,
        Mode = SqliteOpenMode.ReadWrite,
        Pooling = false,
        DefaultTimeout = 5,
    }.ToString());

    private void Prepare()
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(_directory);
        }
        else
        {
            Directory.CreateDirectory(_directory, PrivateDirectory);
        }

        CheckPermissions();
        if (File.Exists(_file))
        {
            return;
        }

        var options = new FileStreamOptions
        {
            Mode = FileMode.OpenOrCreate,
            Access = FileAccess.Write,
            Share = FileShare.ReadWrite,
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = PrivateFile;
        }

        using var file = new FileStream(_file, options);
    }

    private void CheckPermissions()
    {
        if (new FileInfo(_file).LinkTarget is not null)
        {
            throw new InvalidDataException("The publication database must be a regular file owned by this service.");
        }

        if (OperatingSystem.IsWindows())
        {
            return;
        }

        if ((File.GetUnixFileMode(_directory) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0
            || (File.Exists(_file) && (File.GetUnixFileMode(_file) & ~PrivateFile) != 0))
        {
            throw new InvalidDataException("The subscription store must be writable only by its owner and the database must be private.");
        }
    }

    private static void Validate(SubscriptionPublication publication)
    {
        if (publication.Format is not (SubscriptionPublication.LegacyFormat or SubscriptionPublication.CurrentFormat)
            || publication.Format == SubscriptionPublication.LegacyFormat
            && (publication.Xray is not null || publication.Order is not null || publication.ExpiresAt is not null)
            || !ClientRules.IsSubscription(publication.Id) || publication.Version <= 0)
        {
            throw new InvalidDataException("The publication needs a supported format, subscription ID and positive version.");
        }

        if (publication.PublicKeys is null || publication.PublicKeys.Any(key => !Curve25519.IsKey(key)))
        {
            throw new InvalidDataException("The publication contains an invalid public key.");
        }

        var ids = new HashSet<long>();
        if (publication.Configs is null || publication.Configs.Any(config =>
            config is null || config.MemberId <= 0 || !ids.Add(config.MemberId)
            || string.IsNullOrWhiteSpace(config.Name) || string.IsNullOrWhiteSpace(config.FileName)
            || config.Interface is null || config.Endpoint is null || string.IsNullOrWhiteSpace(config.Text)
            || config.Link is not { Length: > 6 } || !config.Link.StartsWith("vpn://", StringComparison.Ordinal)
            || config.Link.Any(char.IsWhiteSpace)))
        {
            throw new InvalidDataException("The publication contains an invalid configuration or duplicate member ID.");
        }

        var memberIds = ids.Select(ConfigItems.Id).ToHashSet(StringComparer.Ordinal);
        if (publication.Xray is { } xray)
        {
            foreach (var member in xray)
            {
                if (member is null || member.Id == Guid.Empty || !memberIds.Add(member.MemberId)
                    || string.IsNullOrWhiteSpace(member.Name) || member.Name.Any(char.IsControl)
                    || member.Links is not { Count: > 0 } links || links.Any(link => !IsVless(link))
                    || links.Count != links.Distinct(StringComparer.Ordinal).Count())
                {
                    throw new InvalidDataException("The publication contains an invalid Xray profile or duplicate member ID.");
                }
            }
        }

        if (publication.Order is { } order
            && (order.Count != memberIds.Count || !memberIds.SetEquals(order)))
        {
            throw new InvalidDataException("The publication order must contain each member ID once.");
        }
    }

    private static bool IsVless(string? link)
    {
        return link is { Length: > 8 and <= 8192 } && link.StartsWith("vless://", StringComparison.Ordinal)
            && !link.Any(char.IsWhiteSpace) && !link.Any(char.IsControl)
            && Uri.TryCreate(link, UriKind.Absolute, out var address)
            && address.HostNameType != UriHostNameType.Unknown && address.Port is > 0 and <= 65535
            && Guid.TryParseExact(address.UserInfo, "D", out var credential) && credential != Guid.Empty;
    }
}
