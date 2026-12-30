using System.Buffers.Text;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using AmneziaGeo.Server.Api.Auth;
using AmneziaGeo.Server.Api.Backup;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Web;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Auth;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Awg.Config;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

#pragma warning disable xUnit1030

namespace AmneziaGeo.Server.Tests;

public sealed class PortableBackupTests : IDisposable
{
    private const string Export = "/api/backup/portable";
    private const string Restore = "/api/backup/restore";
    private const string Password = "portable-test-phrase";
    private const string Url = "https://example.org/releases";
    private const string ClientPurpose = "AmneziaGeo.Xray.ClientCredential.v1";
    private const string PersonalPurpose = "AmneziaGeo.PersonalSubscription.v1";
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("ag-transfer-");
    private readonly Guid _client = Guid.NewGuid();
    private readonly Guid _subscription = Guid.NewGuid();

    public void Dispose()
    {
        Pools.ClearUnder(_folder.FullName);
        _folder.Delete(recursive: true);
    }

    [Fact]
    public async Task HttpsTransferReprotectsSettingsWithoutSharingKeys()
    {
        var ct = TestContext.Current.CancellationToken;
        using var leaf = Certificate();
        var from = Database("source");
        var to = Database("target");
        var source = PortableBackup.Keys(from, false);
        var target = PortableBackup.Keys(to, false);
        await SeedAsync(from, source, ct).ConfigureAwait(false);
        await SeedAsync(to, target, ct).ConfigureAwait(false);
        var old = File.ReadAllBytes(to);
        var incoming = DatabaseRestore.Staged(to);
        var scope = new HashSet<string> { Scopes.ReadBackup };
        var first = Host(from, leaf, source, scope);
        var second = Host(to, leaf, target, scope);
        await using (first.ConfigureAwait(false))
        {
            await using var targetLifetime = second.ConfigureAwait(false);
            await first.StartAsync(ct).ConfigureAwait(false);
            await second.StartAsync(ct).ConfigureAwait(false);
            using var sender = Client(first, leaf);
            using var receiver = Client(second, leaf);
            var request = new { Password };
            using var denied = await sender.PostAsJsonAsync(Export, request, ct).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            scope.Add(Scopes.ManageAccess);
            using var local = await sender.GetAsync("/api/backup", ct).ConfigureAwait(false);
            local.EnsureSuccessStatusCode();
            var sqlite = await local.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            using var plain = new ByteArrayContent(sqlite);
            using var incompatible = await receiver.PostAsync(Restore, plain, ct).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.BadRequest, incompatible.StatusCode);
            var rejection = await incompatible.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            Assert.Contains(PortableBackup.KeysUnavailable, rejection, StringComparison.Ordinal);

            using var download = await sender.PostAsJsonAsync(Export, request, ct).ConfigureAwait(false);
            download.EnsureSuccessStatusCode();
            var archive = await download.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            var hasMagic = archive.AsSpan().StartsWith("AGBK0001"u8);
            Assert.True(hasMagic);
            var exposed = archive.AsSpan().IndexOf("SQLite format"u8);
            Assert.Equal(-1, exposed);
            var wrong = Password + "!";
            using var bad = Upload(archive, wrong);
            using var refused = await receiver.PostAsync(Restore, bad, ct).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            var staged = File.Exists(incoming);
            Assert.False(staged);
            var stillRunning = File.ReadAllBytes(to);
            Assert.Equal(old, stillRunning);
            using var form = Upload(archive, Password);
            using var accepted = await receiver.PostAsync(Restore, form, ct).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
            await first.StopAsync(ct).ConfigureAwait(false);
            await second.StopAsync(ct).ConfigureAwait(false);
        }

        Pools.ClearUnder(_folder.FullName);
        var now = DateTimeOffset.UtcNow;
        var saved = DatabaseRestore.Swap(to, now);
        Assert.NotNull(saved);
        var newest = DatabaseCheck.Newest();
        var available = DatabaseCheck.JudgeRestore(to, newest);
        Assert.True(available.IsSound, available.Message);
        var incompatibleAgain = DatabaseCheck.JudgeRestore(to, newest, source);
        Assert.Equal(PortableBackup.KeysUnavailable, incompatibleAgain.Code);
        Verify(to, target);
        Verify(from, source);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StartupKeepsTheOriginalWhenTheStagedCopyOrBackupFolderCannotBeUsed(bool wrongKeys)
    {
        var ct = TestContext.Current.CancellationToken;
        var path = Database("running");
        var target = PortableBackup.Keys(path, false);
        var source = wrongKeys ? new EphemeralDataProtectionProvider() : target;
        var staged = DatabaseRestore.Staged(path);
        await SeedAsync(path, target, ct).ConfigureAwait(false);
        await SeedAsync(staged, source, ct).ConfigureAwait(false);
        if (!wrongKeys)
        {
            var directory = Path.GetDirectoryName(path)!;
            var blocked = Path.Combine(directory, "backup");
            File.WriteAllText(blocked, "occupied");
        }

        var before = File.ReadAllBytes(path);
        var builder = WebApplication.CreateSlimBuilder([]);
        builder.Configuration["Database:Path"] = path;
        await builder.RestoreDatabaseAsync(ct).ConfigureAwait(false);
        var after = File.ReadAllBytes(path);
        var pending = File.Exists(staged);
        Assert.Equal(before, after);
        Assert.False(pending);
        Verify(path, target);
    }

    [Fact]
    public async Task MenuRestoresTheXrayInboundAndClientWithTheNewServersOwnKeys()
    {
        Skip.IfNot(OperatingSystem.IsLinux());
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var source = new EphemeralDataProtectionProvider();
        var logger = NullLogger<NativeXrayStore>.Instance;
        var store = new NativeXrayStore(bench.Scopes, source, logger);
        var variant = new XrayHostGroup("edge", [3], ["edge.example.test"], 443, false);
        var input = new XrayInterfaceFields("Test", "", 443, "", "/demo", "packet-up", "front.example.test:443",
            ["front.example.test"], ["01"], null, "vpn.example.test", null, PublishedVariants: [variant]);
        var fields = XrayInterfaceBuilder.WithGeneratedKey(input);
        var entry = new NativeXrayInbound(3, "ag-test", fields, true);
        var policy = new XrayClientPolicy(true, 0, 100, 1, "test", 2, null);
        var account = new NativeXrayClient("user", _client, policy, [3]);
        var state = new NativeXrayState { NextId = 4 };
        state.Inbounds.Add(entry);
        state.Clients.Add(account);
        await store.SaveAsync(state, ct).ConfigureAwait(false);
        var backup = new DatabaseBackup(bench.Db);
        var snapshot = await backup.CopyAsync(ct).ConfigureAwait(false);
        var file = Database("incoming");
        File.Move(snapshot, file);
        var exported = PortableBackup.Export(file, Password, source, ct);
        Assert.True(exported.IsSound, exported.Message);
        var sidecars = Directory.GetFiles(_folder.FullName, "server.db-*", SearchOption.AllDirectories);
        Assert.Empty(sidecars);
        var target = Database("recipient");
        var directory = Path.GetDirectoryName(target);
        var cli = Path.Combine(AppContext.BaseDirectory, "AmneziaGeo.Server.Cli.dll");
        var command = $$"""
            export AMNEZIAGEO_DB='{{target}}'
            kind() { printf package; }
            data_dir() { printf '%s' '{{directory}}'; }
            cli_in() { dotnet '{{cli}}' "$@"; }
            cli() { :; }
            panel_state() { printf running; }
            stop_panel() { echo stopped; }
            start_panel() { echo started; }
            fit_host() { :; }
            show_address() { :; }
            restore_copy '{{file}}'
            """;
        File.WriteAllText(target, "previous");
        var wrong = Password + "!\n";
        var denied = await MenuQuestionsTests.RunAsync(command, wrong).ConfigureAwait(false);
        Assert.NotEqual(0, denied.Exit);
        Assert.DoesNotContain("stopped", denied.Told, StringComparison.Ordinal);
        var unchanged = File.ReadAllText(target);
        Assert.Equal("previous", unchanged);
        var correct = Password + "\n";
        var accepted = await MenuQuestionsTests.RunAsync(command, correct).ConfigureAwait(false);
        Assert.DoesNotContain(Password, accepted.Told, StringComparison.Ordinal);
        Assert.DoesNotContain(Password, accepted.Said, StringComparison.Ordinal);
        var restoredSuccessfully = accepted.Exit == 0;
        Assert.True(restoredSuccessfully, accepted.Said);
        Assert.Contains("started", accepted.Told, StringComparison.Ordinal);

        var keys = PortableBackup.Keys(target, true);
        var services = new ServiceCollection();
        var settings = $"Data Source={target};Pooling=False";
        services.AddDbContext<AppDbContext>(options => options.UseSqlite(settings));
        using var provider = services.BuildServiceProvider();
        var scopes = provider.GetRequiredService<IServiceScopeFactory>();
        var loaded = new NativeXrayStore(scopes, keys, logger);
        var restored = await loaded.LoadAsync(ct).ConfigureAwait(false);
        var inbound = Assert.Single(restored.Inbounds);
        var client = Assert.Single(restored.Clients);
        var published = Assert.Single(inbound.Fields.PublishedVariants!);
        var sameKey = inbound.Fields.PrivateKey == fields.PrivateKey && fields.PrivateKey is not null;
        Assert.True(sameKey);
        Assert.Equal("edge", published.Id);
        Assert.Equal(_client, client.Credential);
        Assert.Equal(state.PanelId, restored.PanelId);
    }

    [Fact]
    public async Task ProfileAdmissionRetainsDeviceAndProtectedSessionOnTransfer()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var source = new EphemeralDataProtectionProvider();
        var target = new EphemeralDataProtectionProvider();
        var endpoint = ConfigDefaults.Fresh("awg42");
        var config = await bench.Configs.AddAsync(endpoint, ct).ConfigureAwait(false);
        Assert.NotNull(config.Record);
        var draft = ClientDefaults.Fresh(config.Record.Id, "handset");
        var client = await bench.Clients.AddAsync(draft, ct).ConfigureAwait(false);
        Assert.NotNull(client.Record);
        var id = client.Record.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var access = new ProfileAdmission(bench.Db, source, bench.Scopes);
        var initial = await access.SettingsAsync("awg", id, ct).ConfigureAwait(false);
        var locked = new ProfileAccessDraft(initial.Stamp, true, true);
        await access.SaveAsync("awg", id, locked, false, ct).ConfigureAwait(false);
        var granted = await access.AdmitAsync("awg", id, "phone", true, true, ct).ConfigureAwait(false);
        Assert.NotNull(granted.Secret);
        var copy = await CopyAsync(bench.Db, ct).ConfigureAwait(false);
        var newest = DatabaseCheck.Newest();
        var mismatch = DatabaseCheck.JudgeRestore(copy, newest, target);
        Assert.Equal(PortableBackup.KeysUnavailable, mismatch.Code);
        var export = PortableBackup.Export(copy, Password, source, ct);
        Assert.True(export.IsSound, export.Message);
        var transfer = await RestorePreparation.PrepareAsync(copy, target, Password, ct).ConfigureAwait(false);
        Assert.True(transfer.IsSound, transfer.Message);
        var settings = $"Data Source={copy};Pooling=False";
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(settings).Options;
        using var db = new AppDbContext(options);
        var restored = new ProfileAdmission(db, target, bench.Scopes);
        var same = await restored.AdmitAsync("awg", id, "phone", true, true, ct).ConfigureAwait(false);
        var retained = granted.Secret == same.Secret;
        Assert.True(retained);
        var rejected = await restored.AdmitAsync("awg", id, "unknown", true, true, ct).ConfigureAwait(false);
        Assert.Equal("device-mismatch", rejected.Error);
    }

    [Fact]
    public async Task PreparedDeviceLinksWorkAfterTransferToNewServerKeys()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var source = new EphemeralDataProtectionProvider();
        var target = new EphemeralDataProtectionProvider();
        var ownerId = Guid.NewGuid();
        var owners = new PersonalOwnerRegistry(bench.Db, source);
        var draft = new PersonalOwnerDraft(ownerId, "owner", null, 3, true);
        var owner = await owners.RegisterAsync(draft, ct).ConfigureAwait(false);
        var composition = bench.Services.GetRequiredService<IPersonalComposition>();
        var sourceAssignments = new PersonalAssignmentStore(bench.Db, composition);
        var clock = TimeProvider.System;
        var devices = new PersonalDeviceRegistry(bench.Db, clock, source, sourceAssignments);
        var phone = await devices.PrepareAsync(ownerId, "phone", ct).ConfigureAwait(false);
        var original = await devices.ReadTokenAsync(ownerId, phone.Id, ct).ConfigureAwait(false);
        Assert.NotNull(original);
        var legacy = new PersonalDeviceEntity
        {
            Id = Guid.NewGuid(),
            OwnerId = ownerId,
            Name = "old",
            HardwareHash = new string('b', 64),
            Allowed = true
        };
        bench.Db.PersonalDevices.Add(legacy);
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);

        var copy = await CopyAsync(bench.Db, ct).ConfigureAwait(false);
        var newest = DatabaseCheck.Newest();
        var mismatch = DatabaseCheck.JudgeRestore(copy, newest, target);
        Assert.Equal(PortableBackup.KeysUnavailable, mismatch.Code);
        var export = PortableBackup.Export(copy, Password, source, ct);
        Assert.True(export.IsSound, export.Message);
        var transfer = await RestorePreparation.PrepareAsync(copy, target, Password, ct).ConfigureAwait(false);
        Assert.True(transfer.IsSound, transfer.Message);

        var settings = $"Data Source={copy};Pooling=False";
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(settings).Options;
        using var db = new AppDbContext(options);
        var assignments = new PersonalAssignmentStore(db, composition);
        var registry = new PersonalDeviceRegistry(db, clock, target, assignments);
        var absent = await registry.ReadTokenAsync(ownerId, legacy.Id, ct).ConfigureAwait(false);
        Assert.Null(absent);
        var restored = await registry.ReadTokenAsync(ownerId, phone.Id, ct).ConfigureAwait(false);
        var retained = restored == original;
        Assert.True(retained);
        var installation = new string('a', 64);
        var admission = await registry.RequestAsync(original, "phone-hwid", installation, "phone", ct, owner.SubscriptionId)
            .ConfigureAwait(false);
        Assert.Equal(AdmissionStatus.Allowed, admission.Status);
        Assert.Equal(phone.Id, admission.DeviceId);
        Assert.True(admission.BoundNow);
    }

    [Theory]
    [InlineData("UPDATE PersonalDevices SET TokenHash = NULL")]
    [InlineData("UPDATE PersonalDevices SET ProtectedToken = NULL")]
    [InlineData("UPDATE PersonalDevices SET TokenHash = lower(hex(randomblob(32)))")]
    public async Task IncompleteOrMismatchedDeviceLinksCannotBeExported(string change)
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var source = new EphemeralDataProtectionProvider();
        var ownerId = Guid.NewGuid();
        var owners = new PersonalOwnerRegistry(bench.Db, source);
        var draft = new PersonalOwnerDraft(ownerId, "owner", null, 1, true);
        await owners.RegisterAsync(draft, ct).ConfigureAwait(false);
        var assignments = bench.Services.GetRequiredService<PersonalAssignmentStore>();
        var clock = TimeProvider.System;
        var devices = new PersonalDeviceRegistry(bench.Db, clock, source, assignments);
        await devices.PrepareAsync(ownerId, "phone", ct).ConfigureAwait(false);
        var copy = await CopyAsync(bench.Db, ct).ConfigureAwait(false);
        using (var db = Open(copy))
        {
            using var command = db.CreateCommand();
            command.CommandText = change;
            command.ExecuteNonQuery();
        }

        var newest = DatabaseCheck.Newest();
        var check = DatabaseCheck.JudgeRestore(copy, newest, source);
        Assert.Equal(PortableBackup.KeysUnavailable, check.Code);
        var before = File.ReadAllBytes(copy);
        var export = PortableBackup.Export(copy, Password, source, ct);
        Assert.Equal(PortableBackup.KeysUnavailable, export.Code);
        var after = File.ReadAllBytes(copy);
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task InvalidArchiveNeverReplacesTheInputOrLeavesScratchFiles()
    {
        var ct = TestContext.Current.CancellationToken;
        var from = Database("source");
        var to = Database("target");
        var source = PortableBackup.Keys(from, false);
        var target = PortableBackup.Keys(to, false);
        await SeedAsync(from, source, ct).ConfigureAwait(false);
        var path = Path.ChangeExtension(to, ".agbk");
        File.Copy(from, path);
        var rejected = PortableBackup.Export(path, "short", source, ct);
        Assert.Equal(PortableBackup.PasswordRequired, rejected.Code);
        var verdict = PortableBackup.Export(path, Password, source, ct);
        Assert.True(verdict.IsSound, verdict.Message);
        var bytes = File.ReadAllBytes(path);
        var cut = bytes[..^1];
        var extra = bytes.Append((byte)1).ToArray();
        var body = bytes.ToArray();
        body[64] ^= 1;
        var secret = bytes.ToArray();
        secret[^1] ^= 1;
        foreach (var invalid in new[] { body, secret, cut, extra })
        {
            File.WriteAllBytes(path, invalid);
            var result = PortableBackup.Prepare(path, Password, target, ct);
            Assert.Equal(PortableBackup.CannotOpen, result.Code);
            var actual = File.ReadAllBytes(path);
            Assert.Equal(invalid, actual);
        }

        var leftovers = Directory.GetFiles(_folder.FullName, "backup-*", SearchOption.AllDirectories);
        Assert.Empty(leftovers);
    }

    [Fact]
    public void OldCredentialsAndFederationDataRequireOriginalKeys()
    {
        var file = Database("old");
        var local = PortableBackup.Keys(file, false);
        var remote = new EphemeralDataProtectionProvider();
        using var connection = Open(file);
        using var command = connection.CreateCommand();
        var scope = _client.ToString("N");
        var client = local.CreateProtector(ClientPurpose, scope);
        var credential = client.Protect("client-value");
        var hash = RandomNumberGenerator.GetBytes(32);
        var encoded = Base64Url.EncodeToString(hash);
        var replica = local.CreateProtector("AmneziaGeo.Federation.Replica.v1", encoded);
        var body = replica.Protect("replica-body");
        var proofs = replica.Protect("proofs");
        command.CommandText = """
            CREATE TABLE __EFMigrationsHistory(MigrationId TEXT);
            CREATE TABLE Panel(Id INTEGER);
            CREATE TABLE Configs(Id INTEGER);
            CREATE TABLE AspNetUsers(Id INTEGER);
            CREATE TABLE XrayConfigurations(Id TEXT, Credential TEXT);
            CREATE TABLE FederationPublicReplicas(TokenHash BLOB, Body TEXT, TransportProofs TEXT);
            INSERT INTO XrayConfigurations VALUES ($id, $client);
            INSERT INTO FederationPublicReplicas VALUES ($hash, $body, $proofs);
            """;
        command.Parameters.AddWithValue("$id", _client);
        command.Parameters.AddWithValue("$client", credential);
        command.Parameters.AddWithValue("$hash", hash);
        command.Parameters.AddWithValue("$body", body);
        command.Parameters.AddWithValue("$proofs", proofs);
        command.ExecuteNonQuery();
        var newest = DatabaseCheck.Newest();
        var ok = DatabaseCheck.JudgeRestore(file, newest);
        Assert.True(ok.IsSound, ok.Message);
        var unavailable = DatabaseCheck.JudgeRestore(file, newest, remote);
        Assert.Equal(PortableBackup.KeysUnavailable, unavailable.Code);
        command.CommandText = "UPDATE FederationPublicReplicas SET TransportProofs = 'damaged'";
        command.ExecuteNonQuery();
        var broken = DatabaseCheck.JudgeRestore(file, newest);
        Assert.Equal(PortableBackup.KeysUnavailable, broken.Code);
    }

    private async Task<string> CopyAsync(AppDbContext source, CancellationToken ct)
    {
        var path = Database("transfer");
        var backup = new DatabaseBackup(source);
        var copy = await backup.CopyAsync(ct).ConfigureAwait(false);
        try
        {
            File.Move(copy, path);
            return path;
        }
        finally
        {
            File.Delete(copy);
        }
    }

    private string Database(string name)
    {
        var directory = _folder.CreateSubdirectory(name);
        return Path.Combine(directory.FullName, "server.db");
    }

    private async Task SeedAsync(
        string path,
        IDataProtectionProvider keys,
        CancellationToken ct)
    {
        var connection = $"Data Source={path};Pooling=False";
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        using var database = new AppDbContext(options);
        await database.Database.MigrateAsync(ct).ConfigureAwait(false);
        var scope = _client.ToString("N");
        var id = _subscription.ToString("D");
        var holder = keys.CreateProtector(ClientPurpose, scope);
        var personal = keys.CreateProtector(PersonalPurpose, id);
        var release = keys.CreateProtector("AmneziaGeo.ReleaseSource.Token.v1", Url);
        var token = release.Protect("release-value");
        var tokens = new Dictionary<string, string> { [Url] = token };
        var settings = new { ProtectedTokens = tokens };
        var sync = JsonSerializer.Serialize(settings);
        var client = new XrayClientEntity { Id = _client, Credential = holder.Protect("client-value") };
        var owner = new PersonalOwnerEntity { Id = Guid.NewGuid(), Name = "user" };
        var subscription = new PersonalSubscriptionEntity
        {
            Id = _subscription,
            OwnerId = owner.Id,
            ProtectedToken = personal.Protect("subscription-value"),
            TokenHash = "hashed"
        };
        var updates = new ClientUpdateEntity { Id = 1, ReleaseSyncJson = sync };
        database.XrayClients.Add(client);
        database.PersonalOwners.Add(owner);
        database.PersonalSubscriptions.Add(subscription);
        database.ClientUpdates.Add(updates);
        await database.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    private void Verify(string path, IDataProtectionProvider keys)
    {
        using var db = Open(path);
        using var query = db.CreateCommand();
        query.CommandText = """
            SELECT c.Credential, p.ProtectedToken, u.ReleaseSyncJson
            FROM XrayClients c, PersonalSubscriptions p, ClientUpdates u
            """;
        using var reader = query.ExecuteReader();
        var found = reader.Read();
        Assert.True(found);
        var scope = _client.ToString("N");
        var id = _subscription.ToString("D");
        var credential = reader.GetString(0);
        var token = reader.GetString(1);
        var sync = reader.GetString(2);
        using var document = JsonDocument.Parse(sync);
        var secret = document.RootElement.GetProperty("ProtectedTokens").GetProperty(Url).GetString()!;
        var clear = keys.CreateProtector(ClientPurpose, scope).Unprotect(credential);
        var publication = keys.CreateProtector(PersonalPurpose, id).Unprotect(token);
        var release = keys.CreateProtector("AmneziaGeo.ReleaseSource.Token.v1", Url).Unprotect(secret);
        Assert.Equal("client-value", clear);
        Assert.Equal("subscription-value", publication);
        Assert.Equal("release-value", release);
    }

    private static SqliteConnection Open(string path)
    {
        var settings = $"Data Source={path};Pooling=False";
        var connection = new SqliteConnection(settings);
        connection.Open();
        return connection;
    }

    private static MultipartFormDataContent Upload(byte[] bytes, string password)
    {
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        var key = new StringContent(password);
        form.Add(file, "file", "backup.agbk");
        form.Add(key, "password");
        return form;
    }

    private static WebApplication Host(
        string path,
        X509Certificate2 certificate,
        IDataProtectionProvider keys,
        HashSet<string> permissions)
    {
        var builder = WebApplication.CreateSlimBuilder([]);
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)));
        var auth = new AuthOptions();
        var web = new WebOptions();
        builder.Services.AddSingleton(keys);
        builder.Services.AddSingleton(web);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddServerDatabase(path, auth);
        var app = builder.Build();
        var caller = new Principal(1, "operator", AuthScheme.Password, 1, permissions);
        app.Use((context, next) =>
        {
            context.Items[Bearer.Item] = caller;
            return next(context);
        });
        app.MapBackup();
        return app;
    }

    private static X509Certificate2 Certificate()
    {
        var now = DateTimeOffset.UtcNow;
        var begin = now.AddDays(-1);
        var end = now.AddDays(1);
        var curve = ECCurve.NamedCurves.nistP256;
        using var key = ECDsa.Create(curve);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(begin, end);
    }

    private static HttpClient Client(WebApplication app, X509Certificate2 certificate)
    {
        var expected = certificate.GetCertHashString(HashAlgorithmName.SHA256);
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            ServerCertificateCustomValidationCallback = (_, peer, _, _) =>
                peer?.GetCertHashString(HashAlgorithmName.SHA256) == expected
        };
        var url = app.Urls.Single();
        var address = new Uri(url);
        return new HttpClient(handler) { BaseAddress = address };
    }
}
