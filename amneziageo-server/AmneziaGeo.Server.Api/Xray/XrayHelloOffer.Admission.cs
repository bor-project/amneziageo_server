using System.Text.Json.Serialization;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Api.Services;
using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Xray;

internal sealed partial class XrayHelloOffer
{
    private sealed record Permission(
        bool BindDevice,
        bool AmneziaGeoOnly,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Error,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Credential)
    {
        public override string ToString() => nameof(Permission);
    }

    private static bool Header(HttpRequest request, string name)
    {
        var values = request.Headers[name];
        return values.Count == 1 && values[0] == "1";
    }

    private async Task<Permission> ConfirmAsync(
        HttpContext context,
        string kind,
        string id,
        CancellationToken ct)
    {
        var request = context.Request;
        var ours = Header(request, "X-AmneziaGeo-Client");
        var activating = Header(request, "X-AmneziaGeo-Connect");
        var query = SubscriptionAnswer.XrayQuery(request);
        var decision = activating
            ? await _admission!.AdmitAsync(kind, id, query.Device, ours, true, ct).ConfigureAwait(false)
            : await _admission!.ReadAsync(kind, id, ct).ConfigureAwait(false);
        var credential = default(string);
        var error = decision.Error;
        if (activating && error is null && decision.Restricted)
        {
            if (decision.Secret is { } grant)
            {
                var value = XrayAdmissionMap.Credential(grant);
                credential = value.ToString("D");
            }
            else
            {
                error = "access-unavailable";
            }
        }

        return new Permission(decision.BindDevice, decision.AmneziaGeoOnly, error, credential);
    }

    private async Task<FeatureResponse?> PersonalAsync(
        HttpContext context,
        XrayHelloTicket ticket,
        FederationSigningIdentity identity,
        HelloSubscriptionProbe? probe,
        CancellationToken ct)
    {
        var query =
            from member in _db.PersonalProfiles.AsNoTracking()
            join device in _db.PersonalDevices on member.DeviceId equals device.Id
            join owner in _db.PersonalOwners on device.OwnerId equals owner.Id
            where member.Id == ticket.Profile && member.Protocol == AccessProtocol.Xray
                && member.ServerId == identity.ServerId && member.Allowed && !member.Retiring
                && member.Provisioned && device.Allowed && !device.Revoked && owner.Enabled
            select member;
        var profile = await query.SingleOrDefaultAsync(ct).ConfigureAwait(false);
        if (profile is null || !Guid.TryParseExact(profile.BindingId, "D", out var bindingId)
            || !Guid.TryParseExact(profile.InterfaceId, "D", out var interfaceId) || interfaceId != ticket.Node)
        {
            return null;
        }

        var scope = XrayAdmissionTickets.PersonalScope(profile);
        var subscription = LinkedProfileAccess.Subscription(identity.ServerId, scope);
        if (subscription != ticket.Subscription)
        {
            return null;
        }

        var encrypted = await _db.XrayConfigurations.AsNoTracking()
            .Where(item => item.Id == bindingId && item.Ready && item.InterfaceId == ticket.Node
                && item.Client.PersonalDeviceId == profile.DeviceId)
            .Select(item => item.Client.Credential).SingleOrDefaultAsync(ct).ConfigureAwait(false);
        if (encrypted is null || SubscriptionAnswer.ConfigRevision(encrypted) != ticket.Credential)
        {
            return null;
        }

        var source = context.RequestServices.GetKeyedService<IPersonalFileSource>(AccessProtocol.Xray);
        if (source is null)
        {
            return null;
        }

        var host = context.Request.Host.Host;
        var file = await source.ReadAsync(profile, host, ct).ConfigureAwait(false);
        if (file is null)
        {
            return null;
        }

        var variants = file.Body.Split('\n').Select(XrayHelloLinks.Split).Select(item => item.Link)
            .Select(XrayHelloLinks.Fingerprint).Distinct(StringComparer.Ordinal).ToArray();
        if (!variants.Contains(ticket.Fingerprint, StringComparer.Ordinal))
        {
            return null;
        }

        var id = profile.Id.ToString("D");
        var memberId = "xray-" + id;
        var offered = new XrayOfferedProfile(identity.ServerId, ticket.Node, profile.Id, subscription, memberId, variants);
        var features = new HelloOfferBuilder();
        features.Add("xrayProfile", offered);
        var permission = await ConfirmAsync(context, "personal", id, ct).ConfigureAwait(false);
        features.Add("admission", permission);
        if (permission.Error is null && probe is { IsPersonal: true }
            && context.RequestServices.GetService<HelloSubscriptions>() is { } subscriptions)
        {
            var target = new PersonalHelloTarget(AccessProtocol.Xray, profile.InterfaceId, profile.BindingId);
            var stamp = await subscriptions.PersonalAsync(context, probe, target, ct).ConfigureAwait(false);
            var current = await query.AnyAsync(member => member.Generation == profile.Generation
                && member.BindingId == profile.BindingId, ct).ConfigureAwait(false);
            if (!current)
            {
                return null;
            }

            features.Add(HelloSubscriptionVersion.Feature, stamp);
        }
        var name = profile.Name ?? file.Name;
        return features.Build(name);
    }
}
