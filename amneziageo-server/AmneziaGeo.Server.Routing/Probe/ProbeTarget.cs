using System.Globalization;
using System.Net;
using System.Net.Sockets;
using AmneziaGeo.Server.Routing.Dns;
using AmneziaGeo.Server.Routing.Outbound;

namespace AmneziaGeo.Server.Routing.Probe;

public enum ProbeMethod
{
    Dns,
    Tcp,
    Http,
    Https,
    TcpGreeting,
}

public sealed record ProbeTarget
{
    public ProbeMethod Method { get; }
    public IPEndPoint Server { get; }
    public Uri? Url { get; }

    /// <summary>
    /// ctor
    /// </summary>
    internal ProbeTarget(ProbeMethod method, IPEndPoint server, Uri? url = null)
    {
        Method = method;
        Server = server;
        Url = url;
    }

    public static ProbeTarget? ForOutbound(OutboundConfig outbound)
    {
        var target = Parse(outbound.Probe);
        if (target?.Method == ProbeMethod.Tcp && outbound.Kind == OutboundKind.Xray)
        {
            return new ProbeTarget(ProbeMethod.TcpGreeting, target.Server);
        }

        return target;
    }

    public static ProbeTarget? Parse(string value)
    {
        if (value.Length is 0 or > ProbeDefaults.MaxAddressLength)
        {
            return null;
        }

        var separator = value.IndexOf("://", StringComparison.Ordinal);
        if (separator < 0)
        {
            return DnsRules.Upstream(value, out var resolver) ? new ProbeTarget(ProbeMethod.Dns, resolver) : null;
        }

        var scheme = value[..separator].ToLowerInvariant();
        if (scheme is not ("tcp" or "http" or "https"))
        {
            return null;
        }

        var rest = value[(separator + 3)..];
        var slash = rest.IndexOf('/');
        var authority = slash < 0 ? rest : rest[..slash];
        var usual = scheme switch { "http" => 80, "https" => 443, _ => 0 };
        var endpoint = Endpoint(authority, usual);
        if (endpoint is null)
        {
            return null;
        }

        if (scheme == "tcp")
        {
            return slash < 0 ? new ProbeTarget(ProbeMethod.Tcp, endpoint) : null;
        }

        var path = slash < 0 ? "/" : rest[slash..];
        if (path.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('/' or '-' or '.' or '_' or '~'))
            || !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.AbsolutePath != path)
        {
            return null;
        }

        var method = scheme == "http" ? ProbeMethod.Http : ProbeMethod.Https;
        return new ProbeTarget(method, endpoint, uri);
    }

    public static bool Same(OutboundConfig left, OutboundConfig right)
    {
        if (!Same(left.Probe, right.Probe))
        {
            return false;
        }

        var mixed = (left.Kind == OutboundKind.Xray) != (right.Kind == OutboundKind.Xray);
        return !mixed || Parse(left.Probe)?.Method != ProbeMethod.Tcp;
    }

    public static bool Same(string left, string right)
    {
        if (left == right)
        {
            return true;
        }

        var first = Parse(left);
        return first is not null && first == Parse(right);
    }

    private static IPEndPoint? Endpoint(string authority, int usual)
    {
        var port = usual;
        var host = authority;
        var colon = authority.LastIndexOf(':');
        if (colon >= 0 && colon > authority.LastIndexOf(']'))
        {
            host = authority[..colon];
            var number = authority.AsSpan(colon + 1);
            if (!ushort.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
            {
                return null;
            }

            port = parsed;
        }

        var bracketed = host.StartsWith('[') && host.EndsWith(']');
        var literal = bracketed ? host[1..^1] : host;
        if (port == 0 || literal.Contains('%') || !IPAddress.TryParse(literal, out var address)
            || bracketed != (address.AddressFamily == AddressFamily.InterNetworkV6)
            || !Routable(address, literal))
        {
            return null;
        }

        return new IPEndPoint(address, port);
    }

    private static bool Routable(IPAddress address, string literal)
    {
        if (IPAddress.IsLoopback(address) || address.IsIPv4MappedToIPv6)
        {
            return false;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return !address.Equals(IPAddress.IPv6Any) && !address.IsIPv6LinkLocal && !address.IsIPv6Multicast;
        }

        var bytes = address.GetAddressBytes();
        return address.ToString() == literal && bytes[0] is > 0 and < 224 && !(bytes[0] == 169 && bytes[1] == 254);
    }
}
