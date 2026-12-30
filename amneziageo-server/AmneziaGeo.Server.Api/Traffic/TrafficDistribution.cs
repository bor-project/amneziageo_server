using System.Text.Json;
using System.Text.Json.Serialization;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Dal;

namespace AmneziaGeo.Server.Api.Traffic;

internal sealed record TrafficSlice(
    string Scope,
    int First,
    int Last,
    long? Ceiling,
    ProfileRate Normal,
    ProfileRate Exhausted)
{
    internal ProfileRate Rate(int day, long used)
    {
        if (Ceiling is null)
        {
            return Normal;
        }

        return day < First || day > Last || used >= Ceiling ? Exhausted : Normal;
    }
}

internal sealed record TrafficCommand(long Sequence, TrafficSlice[] Slices)
{
    internal static readonly TrafficCommand Empty = new(0, []);

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Suspended { get; init; }

    internal string Encode() => JsonSerializer.Serialize(this);

    internal static TrafficCommand Read(string text) =>
        text.Length == 0 ? Empty : JsonSerializer.Deserialize<TrafficCommand>(text)!;

    internal static void Suspend(ProfileTrafficEntity account)
    {
        var command = Read(account.Plan);
        if (command.Suspended || command.Slices.Length == 0)
        {
            return;
        }

        var suspended = command with { Suspended = true };
        account.Plan = suspended.Encode();
        account.Applied = 0;
    }

    internal ProfileRate Effective(int day, IEnumerable<ProfileDayEntity> days)
    {
        if (Suspended)
        {
            return new ProfileRate(true, 0, 0);
        }

        var rate = ProfileRate.Unlimited;
        foreach (var slice in Slices)
        {
            var count = default(TrafficAmount);
            foreach (var row in days)
            {
                if (row.Day >= slice.First && row.Day <= slice.Last)
                {
                    count += new TrafficAmount(row.Upload, row.Download);
                }
            }
            var part = slice.Rate(day, count.Bytes);
            rate = rate.Combine(part);
        }
        return rate;
    }

    internal bool Valid()
    {
        if (Sequence < 0 || Slices is not { Length: <= 3 } || Sequence == 0 && Slices.Length != 0)
        {
            return false;
        }
        var seen = new HashSet<string>();
        foreach (var slice in Slices)
        {
            if (slice is null || slice.Scope is not ("owner" or "device" or "profile") || !seen.Add(slice.Scope)
                || slice.First < 0 || slice.Last < slice.First || slice.Last - slice.First > 31 || slice.Ceiling < 0
                || !ValidRate(slice.Normal) || !ValidRate(slice.Exhausted))
            {
                return false;
            }
        }
        return true;
    }

    private static bool ValidRate(ProfileRate? rate) => rate is
    {
        Upload: >= 0 and <= TrafficLimitsRules.MaxBitsPerSecond,
        Download: >= 0 and <= TrafficLimitsRules.MaxBitsPerSecond
    };
}

internal static class TrafficDistribution
{
    internal static void Allocate(
        TrafficHistory history,
        IReadOnlyDictionary<Guid, TrafficGrantEntity> grants)
    {
        foreach (var target in history.Targets)
        {
            if (!target.Current && !Retained(target) && grants.TryGetValue(target.Account.Id, out var released))
            {
                released.Command = string.Empty;
                released.Confirmed = string.Empty;
            }
        }

        var active = history.Targets.Where(t => t.Current).OrderBy(t => t.Account.Id).ToArray();
        var next = active.ToDictionary(t => t.Account.Id, _ => new List<TrafficSlice>());
        var current = grants.ToDictionary(pair => pair.Key, pair => TrafficCommand.Read(pair.Value.Command));
        var previous = grants.ToDictionary(pair => pair.Key, pair => TrafficCommand.Read(pair.Value.Confirmed));
        var capacity = active.ToDictionary(t => t.Account.Id, _ => ProfileRate.Unlimited);
        var scopes = active.SelectMany(t => t.Subjects()).Distinct()
            .OrderBy(subject => subject.Scope switch { "profile" => 0, "device" => 1, _ => 2 });
        foreach (var key in scopes)
        {
            if (!history.Rules.ContainsKey(key))
            {
                continue;
            }

            var members = history.Members(key);
            var window = history.Window(key, members);
            if (window.Limits is not { Enabled: true } limits
                || limits.QuotaBytes == 0 && limits.UploadBitsPerSecond == 0 && limits.DownloadBitsPerSecond == 0)
            {
                continue;
            }

            var group = members.Where(t => t.Current || Retained(t) && grants.ContainsKey(t.Account.Id))
                .OrderByDescending(t => t.Current).ThenBy(t => t.Account.Id).ToArray();
            var count = group.Count(t => t.Current);
            var ids = group.Select(t => t.Account.Id).ToArray();
            var used = ids.Select(id => history.Amount(id, window.First, window.Last).Bytes).ToArray();
            var held = new long[ids.Length];
            var up = new long[ids.Length];
            var down = new long[ids.Length];
            var slowUp = new long[ids.Length];
            var slowDown = new long[ids.Length];
            for (var i = 0; i < ids.Length; i++)
            {
                var id = ids[i];
                Reserve(current[id]);
                Reserve(previous[id]);

                void Reserve(TrafficCommand command)
                {
                    var old = command.Slices.FirstOrDefault(x => x.Scope == key.Scope);
                    if (old is null)
                    {
                        return;
                    }

                    if (old.Last >= window.First && old.Ceiling is { } ceiling)
                    {
                        var already = history.Amount(id, old.First, old.Last).Bytes;
                        var remainder = Math.Max(0, ceiling - already);
                        held[i] = Math.Max(held[i], remainder);
                    }
                    up[i] = Math.Max(up[i], old.Normal.Upload);
                    down[i] = Math.Max(down[i], old.Normal.Download);
                    slowUp[i] = Math.Max(slowUp[i], old.Exhausted.Upload);
                    slowDown[i] = Math.Max(slowDown[i], old.Exhausted.Download);
                }
            }

            var bytes = DivideActive(window.Remaining ?? 0, held, count, true);
            var children = group.Take(count).Select(t => capacity[t.Account.Id]).ToArray();
            var uploads = ShareSpeed(limits.UploadBitsPerSecond, up, children, true);
            var downloads = ShareSpeed(limits.DownloadBitsPerSecond, down, children, false);
            var exceededUp = DivideActive(limits.ExceededUploadBitsPerSecond, slowUp, count);
            var exceededDown = DivideActive(limits.ExceededDownloadBitsPerSecond, slowDown, count);
            for (var i = 0; i < count; i++)
            {
                var normal = Rate(limits.UploadBitsPerSecond, limits.DownloadBitsPerSecond, uploads[i], downloads[i]);
                capacity[ids[i]] = children[i].Combine(normal);
                var exhausted = Rate(limits.ExceededUploadBitsPerSecond, limits.ExceededDownloadBitsPerSecond,
                    exceededUp[i], exceededDown[i]);
                exhausted = normal.Combine(exhausted);
                if (limits.QuotaAction == TrafficQuotaAction.Block)
                {
                    exhausted = new ProfileRate(true, 0, 0);
                }
                var ceiling = window.Remaining.HasValue ? TrafficAmount.Sum(used[i], bytes[i]) : default(long?);
                var slice = new TrafficSlice(key.Scope, window.First, window.Last, ceiling, normal, exhausted);
                next[ids[i]].Add(slice);
            }
        }

        foreach (var (id, slices) in next)
        {
            var grant = grants[id];
            var returning = grant.Sequence > 0 && grant.Command.Length == 0;
            if (!returning && (grant.Sequence != grant.Acknowledged || current[id].Slices.SequenceEqual(slices)))
            {
                continue;
            }
            var allocations = slices.ToArray();
            grant.Sequence = checked(grant.Sequence + 1);
            var command = new TrafficCommand(grant.Sequence, allocations);
            grant.Command = command.Encode();
        }
    }

    private static bool Retained(TrafficTarget target) =>
        target.Profile is { Provisioned: true } or { Retiring: true };

    private static long[] ShareSpeed(
        long available,
        long[] held,
        ProfileRate[] children,
        bool upload)
    {
        var count = children.Length;
        var wanted = new long[count];
        if (available == 0)
        {
            return wanted;
        }

        for (var i = count; i < held.Length; i++)
        {
            available = Math.Max(0, available - held[i]);
        }

        var capacities = children.Select(rate => upload ? rate.Upload : rate.Download)
            .Select(limit => limit == 0 ? long.MaxValue : limit).ToArray();
        var remaining = available;
        var peers = count;
        foreach (var i in Enumerable.Range(0, count).OrderBy(i => capacities[i]))
        {
            var fair = remaining / peers;
            var value = Math.Min(fair, capacities[i]);
            wanted[i] = value;
            remaining -= value;
            peers--;
        }
        var active = held[..count];
        return Assign(available, active, wanted);
    }

    private static long[] DivideActive(
        long available,
        long[] held,
        int active,
        bool preserve = false)
    {
        if (held.Length == active)
        {
            return Divide(available, held, preserve);
        }

        for (var i = active; i < held.Length; i++)
        {
            available = Math.Max(0, available - held[i]);
        }
        var current = held[..active];
        return Divide(available, current, preserve);
    }

    private static ProfileRate Rate(
        long uploadLimit,
        long downloadLimit,
        long up,
        long down)
    {
        var blocked = uploadLimit > 0 && up < 8 || downloadLimit > 0 && down < 8;
        return new ProfileRate(blocked, up, down);
    }

    /// <summary>
    /// Распределяет свободный остаток с учётом неподтверждённых возвратов.
    /// </summary>
    internal static long[] Divide(long available, long[] held, bool preserve = false)
    {
        if (held.Length == 0)
        {
            return [];
        }

        var reserved = held.Aggregate(0L, TrafficAmount.Sum);
        var threshold = available / held.Length / 4;
        if (preserve && reserved == available && held.All(amount => amount > threshold))
        {
            return held;
        }

        var desired = new long[held.Length];
        var exhausted = preserve ? held.Count(amount => amount == 0) : 0;
        var refill = exhausted > 0 && exhausted < held.Length;
        var weight = refill ? (long)held.Length + exhausted : held.Length;
        var share = available / weight;
        var extra = available % weight;
        for (var i = 0; i < held.Length; i++)
        {
            var parts = refill && held[i] == 0 ? 2 : 1;
            var bonus = Math.Min(parts, extra);
            desired[i] = share * parts + bonus;
            extra -= bonus;
        }
        return Assign(available, held, desired);
    }

    private static long[] Assign(
        long available,
        long[] held,
        long[] desired)
    {
        var reserved = held.Aggregate(0L, TrafficAmount.Sum);
        var free = Math.Max(0, available - reserved);
        var answer = new long[held.Length];
        for (var i = 0; i < held.Length; i++)
        {
            var increase = Math.Max(0, desired[i] - held[i]);
            var released = Math.Min(increase, free);
            answer[i] = Math.Min(held[i], desired[i]) + released;
            free -= released;
        }
        return answer;
    }
}
