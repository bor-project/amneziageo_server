using System.Collections.Concurrent;
using System.Globalization;

namespace AmneziaGeo.Server.Routing.Dns;

/// <summary>
/// Holds back the answers the resolver already has.
/// </summary>
public sealed class DnsCache
{
    private readonly ConcurrentDictionary<string, Held> _held = new(StringComparer.Ordinal);

    private readonly TimeProvider _time;

    private readonly int _size;

    private static readonly TimeSpan Grace = TimeSpan.FromMinutes(1);

    /// <summary>
    /// ctor
    /// </summary>
    public DnsCache(int size, TimeProvider? time = null)
    {
        _size = size;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// How many answers are held back.
    /// </summary>
    public int Count => _held.Count;

    /// <summary>
    /// Returns the answer to a question marked with the number the asking side used, or null.
    /// </summary>
    public byte[]? Take(string question, DnsRecordType type, ushort id, string scope = "", bool onFailure = false)
    {
        var key = Key(question, type, scope);
        if (_size == 0 || !_held.TryGetValue(key, out var found))
        {
            return null;
        }

        var now = _time.GetUtcNow();
        var left = found.Until - now;
        if (left <= -Grace)
        {
            _held.TryRemove(new(key, found));

            return null;
        }

        if (left <= TimeSpan.Zero && (!onFailure || !found.CanRetry))
        {
            return null;
        }

        var answer = found.Answer.ToArray();
        DnsMessage.Stamp(answer, id);
        DnsMessage.LimitTtl(answer, (uint)Math.Max(0, left.TotalSeconds), (uint)Math.Max(0, (now - found.Since).TotalSeconds));

        return answer;
    }

    /// <summary>
    /// Holds an answer back for as long as it stays good.
    /// </summary>
    public void Keep(string question, DnsRecordType type, ReadOnlySpan<byte> answer, TimeSpan lifetime, string scope = "", bool canRetry = false)
    {
        if (_size == 0 || lifetime <= TimeSpan.Zero || question.Length == 0)
        {
            return;
        }

        if (_held.Count >= _size)
        {
            Sweep();
        }

        var now = _time.GetUtcNow();
        _held[Key(question, type, scope)] = new Held(answer.ToArray(), now, now + lifetime, canRetry);
    }

    /// <summary>
    /// Drops every answer held back.
    /// </summary>
    public void Clear() => _held.Clear();

    internal void Forget(string name, DnsRecordType type, string scope) =>
        _held.TryRemove(Key(name, type, scope), out _);

    private void Sweep()
    {
        var now = _time.GetUtcNow();
        foreach (var pair in _held)
        {
            if (pair.Value.Until <= now)
            {
                _held.TryRemove(pair);
            }
        }

        foreach (var pair in _held)
        {
            if (_held.Count < _size)
            {
                break;
            }

            _held.TryRemove(pair);
        }
    }

    private static string Key(string question, DnsRecordType type, string scope) =>
        scope + "\0" + ((int)type).ToString(CultureInfo.InvariantCulture) + "|" + question.ToLowerInvariant();

    private readonly record struct Held(byte[] Answer, DateTimeOffset Since, DateTimeOffset Until, bool CanRetry);
}
