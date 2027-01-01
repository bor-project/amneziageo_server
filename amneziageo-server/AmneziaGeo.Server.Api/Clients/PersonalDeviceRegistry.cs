using System.Security.Cryptography;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Clients;

internal enum AdmissionStatus
{
    Denied,
    Pending,
    Allowed,
    Revoked,
    Unpublished,
    Blocked,
}

internal sealed record PersonalAdmission(
    AdmissionStatus Status,
    Guid? OwnerId = null,
    Guid? DeviceId = null,
    bool BoundNow = false);

internal sealed partial class PersonalDeviceRegistry
{
    private static readonly PersonalAdmission Denied = new(AdmissionStatus.Denied);
    private static readonly AssignmentSignals Local = new(new HashSet<Guid>(), new HashSet<Guid>());
    private readonly AppDbContext _db;
    private readonly TimeProvider _clock;
    private readonly IDataProtector _protector;
    private readonly PersonalAssignmentStore _store;

    /// <summary>
    /// ctor
    /// </summary>
    public PersonalDeviceRegistry(
        AppDbContext db,
        TimeProvider clock,
        IDataProtectionProvider protection,
        PersonalAssignmentStore store)
    {
        _db = db;
        _clock = clock;
        _protector = protection.CreateProtector("AmneziaGeo.PersonalDevice.v1");
        _store = store;
    }

    /// <summary>
    /// Резервирует место и ссылку для устройства.
    /// </summary>
    internal Task<PersonalDeviceEntity> PrepareAsync(
        Guid ownerId,
        string name,
        CancellationToken ct) => _db.AloneAsync(async () =>
        {
            var owner = await _db.PersonalOwners.SingleOrDefaultAsync(row => row.Id == ownerId, ct)
                .ConfigureAwait(false) ?? throw PanelFault.Missing();
            if (!owner.Enabled)
            {
                throw PanelFault.Blocked();
            }

            var label = await DeviceNameAsync(ownerId, null, name, ct).ConfigureAwait(false);
            if (await AtLimitAsync(_db, owner, ct).ConfigureAwait(false))
            {
                throw PanelFault.Limit();
            }

            var id = Guid.NewGuid();
            var purpose = id.ToString("D");
            var (lookup, secret) = PersonalTokens.Issue(_protector, id);
            var device = new PersonalDeviceEntity
            {
                Id = id,
                OwnerId = ownerId,
                Name = label,
                HardwareHash = Fingerprint(ownerId, "prepared", purpose),
                TokenHash = lookup,
                ProtectedToken = secret,
                Allowed = true,
            };
            _db.PersonalDevices.Add(device);
            owner.Revision = checked(owner.Revision + 1);
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            return device;
        }, ct);

    internal static string DisplayName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var label = name.Trim();
        if (label.Length > 128 || name.Any(char.IsControl))
        {
            throw PanelFault.Invalid();
        }

        return label;
    }

    internal async Task<string> DeviceNameAsync(
        Guid ownerId,
        Guid? except,
        string name,
        CancellationToken ct)
    {
        var label = DisplayName(name);
        var names = await _db.PersonalDevices.AsNoTracking().Where(d => d.OwnerId == ownerId && d.Id != except)
            .Select(d => d.Name).ToArrayAsync(ct).ConfigureAwait(false);
        if (names.Contains(label, StringComparer.OrdinalIgnoreCase))
        {
            throw PanelFault.Duplicate();
        }

        return label;
    }

    internal async Task<string?> ReadTokenAsync(
        Guid ownerId,
        Guid deviceId,
        CancellationToken ct)
    {
        var stored = await _db.PersonalDevices.AsNoTracking()
            .Where(d => d.OwnerId == ownerId && d.Id == deviceId && d.Allowed && !d.Revoked && d.TokenHash != null)
            .Select(d => d.ProtectedToken).SingleOrDefaultAsync(ct).ConfigureAwait(false);
        if (stored is null)
        {
            return null;
        }

        var purpose = deviceId.ToString("D");
        var protector = _protector.CreateProtector(purpose);
        return protector.Unprotect(stored);
    }

    /// <summary>
    /// Привязывает подготовленное устройство или проверяет прежнюю привязку.
    /// </summary>
    internal Task<PersonalAdmission> RequestAsync(
        string token,
        string hardware,
        string installationKey,
        string? name,
        CancellationToken ct,
        Guid? subscriptionId = null,
        bool lookupOnly = false)
    {
        var hwid = SubscriptionAnswer.NormalizeDevice(hardware);
        var label = name?.Trim();
        if (!IsKey(token) || !IsKey(installationKey) || installationKey == token || hwid is null
            || label is not null && (label.Length is 0 or > 128 || label.Any(char.IsControl)
                || label == hwid || label.Contains(token, StringComparison.OrdinalIgnoreCase)
                || label.Contains(installationKey, StringComparison.OrdinalIgnoreCase)))
        {
            return Task.FromResult(Denied);
        }

        var tokenBytes = RefreshTokenStore.Fingerprint(token);
        var tokenHash = Convert.ToHexStringLower(tokenBytes);
        return _db.AloneAsync(VerifyAsync, ct);

        async Task<PersonalAdmission> VerifyAsync()
        {
            var devices = _db.PersonalDevices.AsNoTracking();
            var target = await devices.SingleOrDefaultAsync(d => d.TokenHash == tokenHash, ct).ConfigureAwait(false);
            var subscriptions = _db.PersonalSubscriptions.AsNoTracking();
            var subscription = target is null
                ? await subscriptions.SingleOrDefaultAsync(s => s.TokenHash == tokenHash, ct).ConfigureAwait(false)
                : await subscriptions.SingleOrDefaultAsync(s => s.OwnerId == target.OwnerId, ct).ConfigureAwait(false);
            if (subscription is null || subscriptionId.HasValue && subscription.Id != subscriptionId)
            {
                return Denied;
            }

            var ownerId = subscription.OwnerId;
            var hardwareHash = Fingerprint(ownerId, "hardware", hwid);
            var proof = Fingerprint(ownerId, "installation", installationKey);
            var members = devices.Where(row => row.OwnerId == ownerId);
            var device = target ?? await members.SingleOrDefaultAsync(row =>
                row.TokenHash == null && row.HardwareHash == hardwareHash, ct).ConfigureAwait(false);
            if (device is null)
            {
                return Denied;
            }

            var owner = await _db.PersonalOwners.AsNoTracking()
                .SingleAsync(row => row.Id == ownerId, ct).ConfigureAwait(false);
            var state = State(owner, subscription, device);
            var now = _clock.GetUtcNow().UtcDateTime;
            var current = members.Where(row => row.Id == device.Id);
            var happ = HappInstallation(ownerId, device.Id);
            if (device.InstallationHash is null || target is not null && Matches(device.InstallationHash, happ))
            {
                if (target is null || lookupOnly || label is null || state != AdmissionStatus.Allowed
                    || await members.AnyAsync(row => row.InstallationHash == proof || row.HardwareHash == hardwareHash, ct)
                        .ConfigureAwait(false))
                {
                    return Denied;
                }

                await current.ExecuteUpdateAsync(update => update
                    .SetProperty(row => row.InstallationHash, proof)
                    .SetProperty(row => row.HardwareHash, hardwareHash)
                    .SetProperty(row => row.LastSeenUtc, now), ct).ConfigureAwait(false);
                await _store.ReconcileAsync(ownerId, Local, ct).ConfigureAwait(false);
                return new PersonalAdmission(state, ownerId, device.Id, BoundNow: true);
            }

            if (!Matches(device.HardwareHash, hardwareHash) || !Matches(device.InstallationHash, proof))
            {
                return Denied;
            }

            if (!lookupOnly)
            {
                await current.ExecuteUpdateAsync(update => update.SetProperty(row => row.LastSeenUtc, now), ct)
                    .ConfigureAwait(false);
            }

            return new PersonalAdmission(state, ownerId, device.Id);
        }
    }

    internal static async Task<bool> AtLimitAsync(
        AppDbContext db,
        PersonalOwnerEntity owner,
        CancellationToken ct)
    {
        if (owner.DeviceLimit == 0)
        {
            return false;
        }

        var used = await db.PersonalDevices.CountAsync(
            row => row.OwnerId == owner.Id && row.Allowed && !row.Revoked, ct).ConfigureAwait(false);
        return used >= owner.DeviceLimit;
    }

    private static AdmissionStatus State(
        PersonalOwnerEntity owner,
        PersonalSubscriptionEntity subscription,
        PersonalDeviceEntity device)
    {
        if (device.Revoked)
        {
            return AdmissionStatus.Revoked;
        }

        if (!owner.Enabled)
        {
            return AdmissionStatus.Blocked;
        }

        if (!subscription.Published)
        {
            return AdmissionStatus.Unpublished;
        }

        return device.Allowed ? AdmissionStatus.Allowed : AdmissionStatus.Pending;
    }

    private static bool IsKey(string? key) =>
        key is { Length: 64 } && key.All(char.IsAsciiHexDigitLower);

    private static string Fingerprint(Guid owner, string kind, string value)
    {
        var input = $"{owner:N}/{kind}/{value}";
        var bytes = RefreshTokenStore.Fingerprint(input);
        return Convert.ToHexStringLower(bytes);
    }

    private static bool Matches(string? stored, string proof)
    {
        if (!IsKey(stored))
        {
            return false;
        }

        var expected = Convert.FromHexString(stored!);
        var actual = Convert.FromHexString(proof);
        return CryptographicOperations.FixedTimeEquals(expected, actual);
    }
}
