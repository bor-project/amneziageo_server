namespace AmneziaGeo.Server.Routing.Host;

/// <summary>
/// Возвращает разрешённые ключи защищённых профилей AWG.
/// </summary>
public interface IAwgAdmission
{
    Task<IReadOnlyDictionary<long, string?>> ReadAsync(CancellationToken ct);
}
