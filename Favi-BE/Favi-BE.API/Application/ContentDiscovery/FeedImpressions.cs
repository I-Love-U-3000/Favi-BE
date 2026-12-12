using StackExchange.Redis;

namespace Favi_BE.API.Application.ContentDiscovery;

public sealed class FeedImpressions(IConnectionMultiplexer redis)
{
    public async Task<(Dictionary<Guid, long> Counts, long Total)> ReadAsync(IReadOnlyList<Guid> ids, CancellationToken ct)
    {
        var db = redis.GetDatabase();
        var counts = ids.Count == 0 ? [] : await db.HashGetAsync("feed:impr", ids.Select(id => (RedisValue)id.ToString()).ToArray()).WaitAsync(ct);
        var total = await db.StringGetAsync("feed:impr:total").WaitAsync(ct);
        return (ids.Select((id, i) => (id, count: counts[i].IsNull ? 0 : (long)counts[i])).ToDictionary(x => x.id, x => x.count),
            total.IsNull ? 0 : (long)total);
    }

    public async Task RecordAsync(IEnumerable<Guid> ids, CancellationToken ct)
    {
        var distinct = ids.Distinct().Select(id => (RedisValue)id.ToString()).ToArray();
        if (distinct.Length == 0) return;
        await redis.GetDatabase().ScriptEvaluateAsync(
            "for i=1,#ARGV do redis.call('HINCRBY',KEYS[1],ARGV[i],1) end redis.call('INCRBY',KEYS[2],#ARGV) return #ARGV",
            new RedisKey[] { "feed:impr", "feed:impr:total" }, distinct).WaitAsync(ct);
    }
}
