using System.Buffers.Text;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Dal;

public sealed record FederationXrayChoice(Guid Id, string Name, string InterfaceName);
public sealed record FederationXrayGrant(Guid Id, string SubscriptionId, byte[] TokenHash);
public sealed record FederationXrayMintedGrant(Guid Id, string Token);

internal sealed class FederationXrayGrantEntity
{
    public Guid Id { get; set; }
    public Guid PeerId { get; set; }
    public required string LinkId { get; set; }
    public required string Role { get; set; }
    public bool PublicOnly { get; set; }
    public Guid ClientId { get; set; }
    public Guid? MemberId { get; set; }
    public required byte[] SourceTokenHash { get; set; }
    public required byte[] TokenHash { get; set; }
}

public sealed partial class FederationStore
{
    public async Task<FederationXrayChoice[]> ReadXrayChoicesAsync(string role, CancellationToken ct)
    {
        var choices = await XrayChoices(role).OrderBy(item => item.Name).ThenBy(item => item.Id)
            .Select(item => new FederationXrayChoice(item.Id, item.Name, item.InterfaceName)).ToArrayAsync(ct).ConfigureAwait(false);
        return choices;
    }

    public async Task<FederationXrayGrant[]> GetXrayGrantsAsync(
        Guid peerId,
        string linkId,
        string role,
        bool publicOnly,
        CancellationToken ct)
    {
        if (!await CanGrantReplicasAsync(peerId, linkId, role, ct, publicOnly).ConfigureAwait(false))
        {
            return [];
        }

        var choices = XrayChoices(role);
        var rows = await XrayGrantRows(peerId, linkId, role, publicOnly).AsNoTracking()
            .Join(choices, grant => grant.MemberId ?? grant.ClientId, source => source.Id,
                (grant, source) => new { Grant = grant, Source = source })
            .OrderBy(item => item.Source.Id).ToArrayAsync(ct).ConfigureAwait(false);
        var grants = new List<FederationXrayGrant>(rows.Length);
        foreach (var item in rows)
        {
            var hash = RefreshTokenStore.Fingerprint(item.Source.SubscriptionId);
            if (item.Grant.ClientId == item.Source.ClientId && CryptographicOperations.FixedTimeEquals(item.Grant.SourceTokenHash, hash))
            {
                grants.Add(new FederationXrayGrant(item.Source.Id, item.Source.SubscriptionId, item.Grant.TokenHash));
            }
        }

        return [.. grants];
    }

    public Task<FederationXrayMintedGrant[]?> SetXrayGrantsAsync(
        Guid peerId,
        string linkId,
        long policyRevision,
        string role,
        bool publicOnly,
        Guid[] selected,
        Guid[] expected,
        CancellationToken ct) => _db.AloneAsync<FederationXrayMintedGrant[]?>(
        async () =>
        {
            if (role is not ("amnezia" or "subscriptions") || selected.Length > MaxReplicaGrants
                || selected.Contains(Guid.Empty) || selected.Distinct().Count() != selected.Length
                || !await Link(peerId, linkId, policyRevision).AnyAsync(ct).ConfigureAwait(false)
                || !await CanGrantReplicasAsync(peerId, linkId, role, ct, publicOnly).ConfigureAwait(false))
            {
                return null;
            }

            var current = await GetXrayGrantsAsync(peerId, linkId, role, publicOnly, ct).ConfigureAwait(false);
            var existing = current.Select(item => item.Id).ToHashSet();
            if (existing.Count != expected.Length || !existing.SetEquals(expected))
            {
                return null;
            }

            var limit = await XrayGrantLimitAsync(peerId, linkId, role, publicOnly, ct).ConfigureAwait(false);
            if (selected.Length > limit)
            {
                return null;
            }

            var added = selected.Where(id => !existing.Contains(id)).ToArray();
            var kept = selected.Where(existing.Contains).ToArray();
            var sources = await XrayChoices(role).Where(item => added.Contains(item.Id)).ToArrayAsync(ct).ConfigureAwait(false);
            if (sources.Length != added.Length)
            {
                return null;
            }

            await XrayGrantRows(peerId, linkId, role, publicOnly).Where(item => !kept.Contains(item.MemberId ?? item.ClientId))
                .ExecuteDeleteAsync(ct).ConfigureAwait(false);
            var grants = new List<FederationXrayGrantEntity>(added.Length);
            var issued = new List<FederationXrayMintedGrant>(added.Length);
            foreach (var item in sources)
            {
                var token = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(TokenBytes));
                grants.Add(new FederationXrayGrantEntity
                {
                    Id = Guid.NewGuid(),
                    PeerId = peerId,
                    LinkId = linkId,
                    Role = role,
                    PublicOnly = publicOnly,
                    ClientId = item.ClientId,
                    MemberId = role == "amnezia" ? item.Id : null,
                    SourceTokenHash = RefreshTokenStore.Fingerprint(item.SubscriptionId),
                    TokenHash = RefreshTokenStore.Fingerprint(token),
                });
                issued.Add(new FederationXrayMintedGrant(item.Id, token));
            }

            await AddReplicaRowsAsync(grants, ct).ConfigureAwait(false);
            return [.. issued];
        },
        ct);

    public async Task<int> XrayGrantLimitAsync(Guid peerId, string linkId, string role, bool publicOnly, CancellationToken ct)
    {
        var originals = await CountReplicaSelectionsAsync(peerId, linkId, role, ct, false).ConfigureAwait(false);
        var projections = await CountReplicaSelectionsAsync(peerId, linkId, role, ct, true).ConfigureAwait(false);
        var opposite = await GetXrayGrantsAsync(peerId, linkId, role, !publicOnly, ct).ConfigureAwait(false);
        return Math.Max(0, MaxReplicaGrants - originals - projections - opposite.Length);
    }

    private IQueryable<FederationXrayGrantEntity> XrayGrantRows(Guid peerId, string linkId, string role, bool publicOnly) =>
        _db.Set<FederationXrayGrantEntity>().Where(item => item.PeerId == peerId && item.LinkId == linkId
            && item.Role == role && item.PublicOnly == publicOnly);

    private IQueryable<XrayChoiceRow> XrayChoices(string role) => role == "subscriptions"
        ? _db.XrayClients.AsNoTracking().Where(item => item.PersonalDeviceId == null && item.SubscriptionId != ""
            && _db.XrayConfigurations.Any(binding => binding.Ready && binding.ClientId == item.Id))
            .Select(item => new XrayChoiceRow { Id = item.Id, ClientId = item.Id, SubscriptionId = item.SubscriptionId, Name = item.Name })
        : from binding in _db.XrayConfigurations.AsNoTracking()
          join inbound in _db.XrayInterfaces.AsNoTracking() on binding.InterfaceId equals inbound.Id
          where binding.Ready && binding.Client.PersonalDeviceId == null && binding.Client.SubscriptionId != ""
          select new XrayChoiceRow
          {
              Id = binding.Id, ClientId = binding.ClientId, SubscriptionId = binding.Client.SubscriptionId,
              Name = binding.Client.Name, InterfaceName = inbound.Name,
          };

    private sealed class XrayChoiceRow
    {
        public Guid Id { get; init; }
        public Guid ClientId { get; init; }
        public required string SubscriptionId { get; init; }
        public required string Name { get; init; }
        public string InterfaceName { get; init; } = "";
    }
}
