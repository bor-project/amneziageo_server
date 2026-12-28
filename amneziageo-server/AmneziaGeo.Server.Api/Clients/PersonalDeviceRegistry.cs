using System.Security.Cryptography;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Clients;

internal enum AdmissionStatus
{
    Denied,
    Pending,
    Allowed,
    Revoked,
    LimitReached,
    Unpublished,
    Blocked,
}

internal sealed record PersonalAdmission(AdmissionStatus Status, Guid? OwnerId = null, Guid? DeviceId = null);

internal sealed class PersonalDeviceRegistry
{
    private static readonly PersonalAdmission Denied = new(AdmissionStatus.Denied);
    private readonly AppDbContext _db;
    private readonly TimeProvider _clock;

    /// <summary>
    /// ctor
    /// </summary>
    public PersonalDeviceRegistry(
        AppDbContext db,
        TimeProvider clock)
    {
        _db = db;
        _clock = clock;
    }

    /// <summary>
    /// Проверяет привязку установки и регистрирует запрос на допуск.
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
        return _db.AloneAsync(FindOrRegisterAsync, ct);

        async Task<PersonalAdmission> FindOrRegisterAsync()
        {
            var subscription = await _db.PersonalSubscriptions.AsNoTracking()
                .SingleOrDefaultAsync(row => row.TokenHash == tokenHash, ct).ConfigureAwait(false);
            if (subscription is null || subscriptionId.HasValue && subscription.Id != subscriptionId)
            {
                return Denied;
            }

            var ownerId = subscription.OwnerId;
            var owner = await _db.PersonalOwners.AsNoTracking()
                .SingleAsync(row => row.Id == ownerId, ct).ConfigureAwait(false);
            var hardwareHash = Fingerprint(ownerId, "hardware", hwid);
            var proof = Fingerprint(ownerId, "installation", installationKey);
            var devices = _db.PersonalDevices.AsNoTracking().Where(row => row.OwnerId == ownerId);
            var existing = await devices.SingleOrDefaultAsync(row => row.HardwareHash == hardwareHash, ct)
                .ConfigureAwait(false);
            if (existing is not null)
            {
                if (!Matches(existing.InstallationHash, proof))
                {
                    return Denied;
                }

                if (!lookupOnly)
                {
                    var now = _clock.GetUtcNow().UtcDateTime;
                    await devices.Where(row => row.Id == existing.Id)
                        .ExecuteUpdateAsync(update => update.SetProperty(row => row.LastSeenUtc, now), ct)
                        .ConfigureAwait(false);
                }
                var state = State(owner, subscription, existing);
                return new PersonalAdmission(state, ownerId, existing.Id);
            }

            if (lookupOnly || label is null || !owner.Enabled || !subscription.Published
                || await devices.AnyAsync(row => row.InstallationHash == proof, ct).ConfigureAwait(false))
            {
                return Denied;
            }

            if (await AtLimitAsync(_db, owner, ct).ConfigureAwait(false))
            {
                return new PersonalAdmission(AdmissionStatus.LimitReached);
            }

            var device = new PersonalDeviceEntity
            {
                Id = Guid.NewGuid(),
                OwnerId = ownerId,
                Name = label,
                HardwareHash = hardwareHash,
                InstallationHash = proof,
                LastSeenUtc = _clock.GetUtcNow().UtcDateTime,
            };
            _db.PersonalDevices.Add(device);
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            _db.Entry(device).State = EntityState.Detached;
            return new PersonalAdmission(AdmissionStatus.Pending, ownerId, device.Id);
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
