namespace AmneziaGeo.Server.Routing.Outbound;

public interface IXrayOutbound
{
    Task StartAsync(OutboundConfig connection, CancellationToken ct);
    Task StopAsync(string name, CancellationToken ct);
    bool IsRunning(OutboundConfig connection);
}
