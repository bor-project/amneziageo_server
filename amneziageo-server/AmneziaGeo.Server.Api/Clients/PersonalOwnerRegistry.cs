using System.Security.Cryptography;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Dal;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Clients;

internal sealed record PersonalOwnerDraft(
    Guid Id,
    string Name,
    long? TemplateId,
    int DeviceLimit,
    bool Published);

internal sealed record PersonalOwner(
    Guid Id,
    Guid SubscriptionId,
    string Name,
    long? TemplateId,
    int DeviceLimit,
    bool Enabled,
    bool Published)
{
    internal string Title(PanelSettings panel, string publisher) =>
        SubscriptionName.Fill(panel.SubscriptionNameTemplate, publisher, Name, Id);
}

internal sealed class PersonalOwnerRegistry
{
    private readonly AppDbContext _db;
    private readonly IDataProtector _protector;

    /// <summary>
    /// ctor
    /// </summary>
    public PersonalOwnerRegistry(
        AppDbContext db,
        IDataProtectionProvider protection)
    {
        _db = db;
        _protector = protection.CreateProtector("AmneziaGeo.PersonalSubscription.v1");
    }

    /// <summary>
    /// Создаёт владельца и его единственную подписку.
    /// </summary>
    internal async Task<PersonalOwner> RegisterAsync(PersonalOwnerDraft draft, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentException.ThrowIfNullOrWhiteSpace(draft.Name);
        var name = draft.Name.Trim();
        if (draft.Id == Guid.Empty || name.Length > 128 || name.Any(char.IsControl)
            || draft.DeviceLimit < 0 || draft.TemplateId is <= 0)
        {
            throw new ArgumentException("Invalid personal owner.");
        }

        var transaction = await _db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using (transaction.ConfigureAwait(false))
        {
            var existing = await FindAsync(draft.Id, ct).ConfigureAwait(false);
            if (existing is not null)
            {
                if (existing.Name != name || existing.TemplateId != draft.TemplateId
                    || existing.DeviceLimit != draft.DeviceLimit || existing.Published != draft.Published)
                {
                    throw new InvalidOperationException("The owner already exists with different settings.");
                }

                return existing;
            }

            if (draft.TemplateId is { } templateId
                && !await _db.Templates.AnyAsync(row => row.Id == templateId, ct).ConfigureAwait(false))
            {
                throw new ArgumentException("Unknown client template.");
            }

            var owner = new PersonalOwnerEntity
            {
                Id = draft.Id,
                Name = name,
                TemplateId = draft.TemplateId,
                DeviceLimit = draft.DeviceLimit,
                Revision = 1,
            };
            var subscription = Issue(owner.Id, draft.Published);
            _db.PersonalOwners.Add(owner);
            _db.PersonalSubscriptions.Add(subscription);
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return new PersonalOwner(
                owner.Id,
                subscription.Id,
                owner.Name,
                owner.TemplateId,
                owner.DeviceLimit,
                owner.Enabled,
                subscription.Published);
        }
    }

    internal Task<PersonalOwner?> FindAsync(Guid id, CancellationToken ct)
    {
        var query =
            from owner in _db.PersonalOwners.AsNoTracking()
            join subscription in _db.PersonalSubscriptions on owner.Id equals subscription.OwnerId
            where owner.Id == id
            select new PersonalOwner(
                owner.Id,
                subscription.Id,
                owner.Name,
                owner.TemplateId,
                owner.DeviceLimit,
                owner.Enabled,
                subscription.Published);

        return query.SingleOrDefaultAsync(ct);
    }

    internal async Task<string?> ReadTokenAsync(
        Guid ownerId,
        Guid subscriptionId,
        CancellationToken ct)
    {
        var stored = await _db.PersonalSubscriptions.AsNoTracking()
            .Where(s => s.OwnerId == ownerId && s.Id == subscriptionId && s.Published)
            .Select(s => s.ProtectedToken).SingleOrDefaultAsync(ct).ConfigureAwait(false);
        if (stored is null)
        {
            return null;
        }

        var purpose = subscriptionId.ToString("D");
        var protector = _protector.CreateProtector(purpose);
        return protector.Unprotect(stored);
    }

    private PersonalSubscriptionEntity Issue(Guid ownerId, bool published)
    {
        var subscriptionId = Guid.NewGuid();
        var purpose = subscriptionId.ToString("D");
        var protector = _protector.CreateProtector(purpose);
        var random = RandomNumberGenerator.GetBytes(32);
        var token = Convert.ToHexStringLower(random);
        var hash = RefreshTokenStore.Fingerprint(token);
        var lookup = Convert.ToHexStringLower(hash);
        var secret = protector.Protect(token);
        return new PersonalSubscriptionEntity
        {
            Id = subscriptionId,
            OwnerId = ownerId,
            Published = published,
            TokenHash = lookup,
            ProtectedToken = secret,
        };
    }
}
