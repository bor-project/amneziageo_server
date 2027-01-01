using AmneziaGeo.Server.Core.PersonalSubscriptions;

namespace AmneziaGeo.Server.Subscriptions;

public static class PersonalSelection
{
    public static AccessProtocol? Parse(string? protocol) => protocol switch
    {
        "awg" => AccessProtocol.Awg,
        "xray" => AccessProtocol.Xray,
        _ => null
    };

    public static string? Code(AccessProtocol? protocol) => protocol switch
    {
        AccessProtocol.Awg => "awg",
        AccessProtocol.Xray => "xray",
        _ => null
    };

    public static string Query(AccessProtocol? protocol)
    {
        var code = Code(protocol);
        return code is null ? "format=mixed" : "format=mixed&protocol=" + code;
    }
}
