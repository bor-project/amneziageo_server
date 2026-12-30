using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Clients;

internal sealed record AdmissionResult(
    bool BindDevice,
    bool AmneziaGeoOnly,
    bool Bound,
    string? Error,
    [property: JsonIgnore] string? Secret)
{
    internal static readonly AdmissionResult Open = new(false, false, false, null, null);
    internal static readonly AdmissionResult Missing = new(true, true, false, "access-unavailable", null);

    public bool Restricted => BindDevice || AmneziaGeoOnly;

    public override string ToString() =>
        $"BindDevice={BindDevice}, AmneziaGeoOnly={AmneziaGeoOnly}, Bound={Bound}, Error={Error}";
}

internal sealed partial class ProfileAdmission
{
    private readonly AppDbContext _db;
    private readonly IDataProtectionProvider _protection;
    private readonly IDataProtector _protector;
    private readonly IServiceScopeFactory _scopes;

    /// <summary>
    /// ctor
    /// </summary>
    public ProfileAdmission(
        AppDbContext db,
        IDataProtectionProvider protection,
        IServiceScopeFactory scopes)
    {
        _db = db;
        _protection = protection;
        _scopes = scopes;
        _protector = protection.CreateProtector(ProfileAdmissionEntity.Purpose);
    }

    private sealed record Policy(
        AdmissionTarget Target,
        ProfileAdmissionEntity? Rule,
        ProfileAdmissionEntity? Template)
    {
        internal bool Bind => Rule?.BindDevice ?? Template?.BindDevice ?? false;
        internal bool Only => Rule?.AmneziaGeoOnly ?? Template?.AmneziaGeoOnly ?? false;
        internal int Flags => (Bind ? 1 : 0) | (Only ? 2 : 0);
        internal bool Bound => Bind && Rule?.DeviceHash is not null;
        internal bool Active => Flags != 0 && Rule?.ActiveFlags == Flags && Rule.ProtectedSecret is not null
            && (!Bind || Bound);
    }

    internal async Task<AdmissionResult> ReadAsync(
        string kind,
        string id,
        CancellationToken ct)
    {
        var policy = await PolicyAsync(kind, id, ct).ConfigureAwait(false);
        return policy is null ? AdmissionResult.Missing : Result(policy);
    }

    internal async Task<bool> IsNewXrayRestrictedAsync(Guid? personalBindingId, CancellationToken ct)
    {
        if (personalBindingId is { } key)
        {
            var id = key.ToString("D");
            var profile = await _db.PersonalProfiles.AsNoTracking()
                .Where(row => row.Protocol == AccessProtocol.Xray && row.BindingId == id)
                .Select(row => (Guid?)row.Id).SingleOrDefaultAsync(ct).ConfigureAwait(false);
            if (profile is { } member)
            {
                var memberId = member.ToString("D");
                var policy = await PolicyAsync("personal", memberId, ct).ConfigureAwait(false);
                return policy is null || policy.Flags != 0;
            }
        }

        var fallback = ProfileAdmissionRules.Template(_db, null);
        return await fallback.AnyAsync(row => row.BindDevice == true || row.AmneziaGeoOnly == true, ct)
            .ConfigureAwait(false);
    }

    internal async Task<Dictionary<string, AdmissionResult>> ReadAllAsync(
        string kind,
        CancellationToken ct)
    {
        var results = new Dictionary<string, AdmissionResult>(StringComparer.OrdinalIgnoreCase);
        var rules = await _db.ProfileAdmissions.AsNoTracking()
            .Where(row => row.PersonalId != null || row.TemplateId != null || row.DefaultSlot != null ||
                kind == "awg" && row.ClientId != null || kind == "xray" && row.XrayId != null)
            .ToListAsync(ct).ConfigureAwait(false);
        if (!rules.Any(row => row.BindDevice == true || row.AmneziaGeoOnly == true))
        {
            return results;
        }

        var templates = rules.Where(row => row.TemplateId.HasValue || row.DefaultSlot.HasValue)
            .ToDictionary(row => row.TemplateId ?? 0L);
        var personal = rules.Where(row => row.PersonalId.HasValue).ToDictionary(row => row.PersonalId!.Value);
        var peers = rules.Where(row => row.ClientId.HasValue).ToDictionary(row => row.ClientId!.Value);
        var bindings = rules.Where(row => row.XrayId.HasValue).ToDictionary(row => row.XrayId!.Value);
        var targets = await AdmissionTarget.All(_db, kind).ToListAsync(ct).ConfigureAwait(false);
        foreach (var target in targets)
        {
            var rule = target.PersonalId is { } profile ? personal.GetValueOrDefault(profile)
                : target.ClientId is { } peer ? peers.GetValueOrDefault(peer)
                : bindings.GetValueOrDefault(target.XrayId!.Value);
            var templateKey = target.TemplateId ?? 0L;
            var template = templates.GetValueOrDefault(templateKey);
            var policy = new Policy(target, rule, template);
            if (policy.Flags != 0)
            {
                var value = Result(policy);
                results.Add(target.Key, value);
            }
        }

        return results;
    }

    internal async Task<AdmissionResult> AdmitAsync(
        string kind,
        string id,
        string? hwid,
        bool amneziaGeo,
        bool connect,
        CancellationToken ct)
    {
        var normalized = SubscriptionAnswer.NormalizeDevice(hwid);
        if (!connect)
        {
            var policy = await PolicyAsync(kind, id, ct).ConfigureAwait(false);
            var preview = Check(policy, normalized, amneziaGeo);
            return policy?.Rule?.Pending == true && preview.Error is null
                ? preview with { Secret = null, Error = "access-unavailable" }
                : preview;
        }

        var decision = await _db.AloneAsync(RegisterAsync, ct).ConfigureAwait(false);
        if (decision.Sync is null)
        {
            return decision.Result;
        }

        var applied = await ApplyAsync(kind, id, decision.Sync).ConfigureAwait(false);
        return applied ? decision.Result : decision.Result with { Secret = null, Error = "access-unavailable" };

        async Task<(AdmissionResult Result, ProfileAdmissionEntity? Sync)> RegisterAsync()
        {
            var policy = await PolicyAsync(kind, id, ct).ConfigureAwait(false);
            var result = Check(policy, normalized, amneziaGeo);
            if (result.Error is not null || policy is null || policy.Flags == 0 || policy.Active)
            {
                return (result, result.Error is null && policy?.Rule?.Pending == true ? policy.Rule : null);
            }

            var rule = policy.Rule ?? policy.Target.NewRule();
            if (policy.Bind && rule.XrayId.HasValue &&
                !await XrayAdmissionDevices.ClaimAsync(_db, _protection, rule, normalized!, ct).ConfigureAwait(false))
            {
                return (result with { Secret = null, Error = "device-mismatch" }, null);
            }
            var random = RandomNumberGenerator.GetBytes(32);
            var secret = Convert.ToBase64String(random);
            var protector = Protector(rule);
            rule.ProtectedSecret = protector.Protect(secret);
            rule.DeviceHash = policy.Bind ? Fingerprint(rule, normalized!) : null;
            rule.ActiveFlags = policy.Flags;
            await StoreAsync(rule, ct).ConfigureAwait(false);
            var granted = result with { Bound = policy.Bind, Secret = secret };
            return (granted, rule);
        }
    }

    private AdmissionResult Check(Policy? policy, string? hwid, bool amneziaGeo)
    {
        if (policy is null || policy.Target.IsTemplate || policy.Target.Remote)
        {
            return AdmissionResult.Missing;
        }

        if (policy.Only && !amneziaGeo)
        {
            return new AdmissionResult(policy.Bind, true, policy.Bound, "amneziageo-required", null);
        }

        if (policy.Bind && hwid is null)
        {
            return new AdmissionResult(true, policy.Only, policy.Bound, "device-id-required", null);
        }

        if (policy.Bound && policy.Rule!.DeviceHash != Fingerprint(policy.Rule, hwid!))
        {
            return new AdmissionResult(true, policy.Only, true, "device-mismatch", null);
        }

        return Result(policy);
    }

    private AdmissionResult Result(Policy policy)
    {
        if (policy.Flags == 0)
        {
            return AdmissionResult.Open;
        }

        var secret = default(string);
        if (policy.Active)
        {
            var protector = Protector(policy.Rule!);
            secret = protector.Unprotect(policy.Rule!.ProtectedSecret!);
        }

        return new AdmissionResult(policy.Bind, policy.Only, policy.Bound, null, secret);
    }

    private IDataProtector Protector(ProfileAdmissionEntity entity)
    {
        var scope = entity.Id.ToString("N");
        return _protector.CreateProtector(scope);
    }

    private static string Fingerprint(ProfileAdmissionEntity entity, string id)
    {
        var input = $"{entity.Id:N}\n{id}";
        var bytes = Encoding.UTF8.GetBytes(input);
        var digest = SHA256.HashData(bytes);
        return Convert.ToHexStringLower(digest);
    }

    private async Task<Policy?> PolicyAsync(
        string kind,
        string id,
        CancellationToken ct)
    {
        var target = await AdmissionTarget.FindAsync(_db, kind, id, ct).ConfigureAwait(false);
        if (target is null)
        {
            return null;
        }

        var rule = await target.Rules(_db).AsNoTracking().SingleOrDefaultAsync(ct).ConfigureAwait(false);
        var template = target.IsTemplate ? null : await ProfileAdmissionRules.Template(_db, target.TemplateId)
            .AsNoTracking().SingleOrDefaultAsync(ct).ConfigureAwait(false);
        return new Policy(target, rule, template);
    }

    private async Task StoreAsync(ProfileAdmissionEntity rule, CancellationToken ct)
    {
        var create = rule.Revision == Guid.Empty;
        rule.Revision = Guid.NewGuid();
        rule.Pending = true;
        var entry = _db.Entry(rule);
        entry.State = create ? EntityState.Added : EntityState.Modified;
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        entry.State = EntityState.Detached;
    }

    private async Task<bool> ApplyAsync(
        string kind,
        string id,
        ProfileAdmissionEntity rule)
    {
        using var scope = _scopes.CreateScope();
        var sync = scope.ServiceProvider.GetService<ProfileAdmissionSync>();
        var ct = CancellationToken.None;
        if (sync is not null && !await sync.ApplyAsync(kind, id, ct).ConfigureAwait(false))
        {
            return false;
        }

        var count = await _db.ProfileAdmissions.Where(row => row.Id == rule.Id && row.Revision == rule.Revision)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.Pending, false), ct).ConfigureAwait(false);
        if (count == 1)
        {
            var changes = scope.ServiceProvider.GetService<ProfileAccessChanges>();
            changes?.Published();
        }
        return count == 1;
    }

}
