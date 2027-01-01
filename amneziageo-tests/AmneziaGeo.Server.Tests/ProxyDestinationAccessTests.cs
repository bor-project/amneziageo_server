using System.Text.Json;
using AmneziaGeo.Server.Api.Proxies;
using AmneziaGeo.Server.Core.Proxy;
using AmneziaGeo.Server.Routing.XHttp;

namespace AmneziaGeo.Server.Tests;

public sealed class ProxyDestinationAccessTests
{
    [Fact]
    public void NormalizedSelectedPolicyPreservesLegacyAndExplicitAccessByPort()
    {
        var policy = SelectedPolicy();
        var serialized = ProxyTargetRules.Write(policy);
        var stored = ProxyTargetRules.Read(serialized);
        Assert.NotNull(stored);
        Assert.Equal("vpn.example.test", stored.Destinations[0].Host);
        Assert.True(stored.Destinations[0].AllowAnonymous);
        Assert.False(stored.Destinations[1].AllowAnonymous);
        Assert.Null(stored.Destinations[2].AllowAnonymous);

        using var document = JsonDocument.Parse(serialized);
        var rows = document.RootElement.GetProperty("destinations");
        Assert.False(rows[2].TryGetProperty("allowAnonymous", out _));

        var first = ProxyTargetRules.AllowsAnonymous(stored, "VPN.EXAMPLE.TEST.", 44101, fallback: false);
        var second = ProxyTargetRules.AllowsAnonymous(stored, "vpn.example.test", 44102, fallback: true);
        var legacyOff = ProxyTargetRules.AllowsAnonymous(stored, "vpn.example.test", 44103, fallback: false);
        var legacyOn = ProxyTargetRules.AllowsAnonymous(stored, "vpn.example.test", 44103, fallback: true);
        var outside = ProxyTargetRules.AllowsAnonymous(stored, "vpn.example.test", 44104, fallback: true);
        Assert.True(first);
        Assert.False(second);
        Assert.False(legacyOff);
        Assert.True(legacyOn);
        Assert.False(outside);

        var anonymous = ProxyTargetRules.HasAnonymousTargets(stored, fallback: false);
        var protectedTargets = ProxyTargetRules.HasProtectedTargets(stored, fallback: true);
        Assert.True(anonymous);
        Assert.True(protectedTargets);
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("POST")]
    public void SignedHttpOpenSeparatesAnonymousAndActiveNamedCredentials(string method)
    {
        var policy = SelectedPolicy();
        var active = Guid.NewGuid().ToString("D");
        var old = Guid.NewGuid().ToString("D");
        var revoked = Guid.NewGuid().ToString("D");
        var credentials = new[] { active, old, ProxyAccess.AnonymousCredential };
        var activeIdentity = ProxyAccess.HttpIdentity(active);
        var oldIdentity = ProxyAccess.HttpIdentity(old);
        var revokedIdentity = ProxyAccess.HttpIdentity(revoked);
        var anonymousIdentity = ProxyAccess.HttpIdentity(ProxyAccess.AnonymousCredential);
        var bearerIds = new[] { activeIdentity };
        var listener = new XHttpProxy(1, 18080, "relay", credentials, policy, method, true, bearerIds);
        var activeHeader = "Bearer " + active;
        var revokedHeader = "Bearer " + revoked;
        var anonymousHeader = "Bearer " + ProxyAccess.AnonymousCredential;

        Assert.True(XHttpHost.AllowsRequest(listener, "", anonymousIdentity, "vpn.example.test", 44101));
        Assert.False(XHttpHost.AllowsRequest(listener, "", anonymousIdentity, "vpn.example.test", 44102));
        Assert.True(XHttpHost.AllowsRequest(listener, "", anonymousIdentity, "vpn.example.test", 44103));
        Assert.False(XHttpHost.AllowsRequest(listener, "", anonymousIdentity, "vpn.example.test", 44104));
        Assert.True(XHttpHost.AllowsRequest(listener, activeHeader, activeIdentity, "vpn.example.test", 44102));
        Assert.False(XHttpHost.AllowsRequest(listener, "", activeIdentity, "vpn.example.test", 44102));
        Assert.True(XHttpHost.AllowsRequest(listener, "", oldIdentity, "vpn.example.test", 44102));
        Assert.False(XHttpHost.AllowsRequest(listener, revokedHeader, revokedIdentity, "vpn.example.test", 44101));
        Assert.False(XHttpHost.AllowsRequest(listener, revokedHeader, anonymousIdentity, "vpn.example.test", 44101));
        Assert.False(XHttpHost.AllowsRequest(listener, anonymousHeader, anonymousIdentity, "vpn.example.test", 44101));

        var protectedOnly = new ProxyTargets(true, [new("vpn.example.test", 44102) { AllowAnonymous = false }]);
        var withoutAnonymous = listener with { Targets = protectedOnly };
        Assert.False(XHttpHost.AllowsRequest(withoutAnonymous, "", anonymousIdentity, null, null));
        var config = XHttpFile.Render(withoutAnonymous);
        Assert.DoesNotContain(ProxyAccess.AnonymousCredential, config);
        var mixedConfig = XHttpFile.Render(listener);
        Assert.Contains(ProxyAccess.AnonymousCredential, mixedConfig);
        Assert.NotEqual(config, mixedConfig);

        var legacyDisabled = listener with { AllowAnonymous = false };
        var legacyDisabledConfig = XHttpFile.Render(legacyDisabled);
        Assert.Contains(ProxyAccess.AnonymousCredential, legacyDisabledConfig);
        Assert.NotEqual(mixedConfig, legacyDisabledConfig);
    }

    [Fact]
    public void BearerValidationRejectsMalformedRevokedAndPublicCredentials()
    {
        var active = Guid.NewGuid().ToString("D");
        var revoked = Guid.NewGuid().ToString("D");
        var uppercaseAnonymous = ProxyAccess.AnonymousCredential.ToUpperInvariant();
        var stored = new[] { active, ProxyAccess.AnonymousCredential, uppercaseAnonymous };
        var activeHeader = "Bearer " + active;
        var revokedHeader = "Bearer " + revoked;
        var anonymousHeader = "Bearer " + ProxyAccess.AnonymousCredential;
        var uppercaseAnonymousHeader = "Bearer " + uppercaseAnonymous;
        var malformed = "Basic " + active;
        Assert.True(ProxyAccess.ValidBearer(stored, activeHeader));
        Assert.False(ProxyAccess.ValidBearer(stored, revokedHeader));
        Assert.False(ProxyAccess.ValidBearer(stored, anonymousHeader));
        Assert.False(ProxyAccess.ValidBearer(stored, uppercaseAnonymousHeader));
        Assert.False(ProxyAccess.ValidBearer(stored, malformed));
        Assert.False(ProxyAccess.ValidBearer(stored, ""));
    }

    [Fact]
    public void QuicUsesDisjointCredentialAndAnonymousDestinationRules()
    {
        var policy = SelectedPolicy();
        var active = Guid.NewGuid().ToString("D");
        var keys = new[] { active, ProxyAccess.AnonymousCredential };
        var proxy = new ProxyServiceEntry(1, "relay", "quic", "proxy.example.test", 443, "relay", keys,
            Targets: policy, AllowAnonymous: true);
        var proxies = new[] { proxy };
        var rules = QuicHost.Rules(proxies);
        var parts = rules.Split("  - name: ");
        var named = parts.Single(part => part.StartsWith("proxy-1\n", StringComparison.Ordinal));
        var anonymous = parts.Single(part => part.StartsWith("proxy-1-anonymous\n", StringComparison.Ordinal));
        Assert.Contains("!Authorization", named);
        Assert.Contains(active, named);
        Assert.DoesNotContain(ProxyAccess.AnonymousCredential, named);
        Assert.Contains("44101", named);
        Assert.Contains("44102", named);
        Assert.Contains("44103", named);
        Assert.Contains("!NoAuthorization ''", anonymous);
        Assert.Contains("44101", anonymous);
        Assert.DoesNotContain("44102", anonymous);
        Assert.Contains("44103", anonymous);
        Assert.DoesNotContain("0.0.0.0/0", anonymous);
    }

    [Fact]
    public void LegacyPackageFormatRejectsOverridesAndExportChoosesVersionTwo()
    {
        var policy = SelectedPolicy();
        var credentials = new[] { Guid.NewGuid().ToString("D") };
        var entry = new ProxyServiceEntry(1, "relay", "websocket", "proxy.example.test", 443, "relay", credentials,
            Targets: policy);
        var entries = new[] { entry };
        var old = new ProxyCatalog(1, entries);
        Assert.Throws<InvalidDataException>(() => ProxyCatalog.Check(old));
        var current = ProxyCatalog.ForExport(entries);
        Assert.Equal(2, current.Version);
        ProxyCatalog.Check(current);

        var legacyTargets = new ProxyTargets(true, [new("vpn.example.test", 44101)]);
        var inherited = new[] { entry with { Targets = legacyTargets } };
        var legacy = ProxyCatalog.ForExport(inherited);
        Assert.Equal(1, legacy.Version);
        ProxyCatalog.Check(legacy);
    }

    private static ProxyTargets SelectedPolicy()
    {
        var destinations = new ProxyDestination[]
        {
            new("VPN.EXAMPLE.TEST.", 44101) { AllowAnonymous = true },
            new("vpn.example.test", 44102) { AllowAnonymous = false },
            new("vpn.example.test", 44103),
        };
        return new ProxyTargets(true, destinations);
    }
}
