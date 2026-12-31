using System.Text.Json;
using Favi_BE.Data;
using Favi_BE.Models.Enums;
using Favi_BE.Modules.ContentDiscovery.Application.Contracts;
using Microsoft.EntityFrameworkCore;
using StackExchange.Redis;

namespace Favi_BE.API.Application.ContentDiscovery;

/// <summary>
/// Graph candidate source backed by PostgreSQL social graph (1-hop follows, mutuals,
/// and 2-hop friend engagements) with optional Redis caching.
/// </summary>
public sealed class PostgresGraphCandidateSource(
    AppDbContext db,
    IConnectionMultiplexer? redis = null) : IGraphCandidateSource
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(5);

    public async Task<IReadOnlyList<GraphCandidate>> GetAsync(
        Guid userId, IReadOnlyList<string> topics, int limit, CancellationToken ct)
    {
        if (limit <= 0) return [];

        var cacheKey = $"coldstart:graph:{userId}";
        if (redis is not null)
        {
            try
            {
                var cached = await redis.GetDatabase().StringGetAsync(cacheKey).WaitAsync(ct);
                if (cached.HasValue)
                {
                    var items = JsonSerializer.Deserialize<GraphCandidate[]>((string)cached!);
                    if (items is not null) return items.Take(limit).ToArray();
                }
            }
            catch (RedisException) { /* Fall back to PostgreSQL if Redis is unavailable. */ }
        }

        var followeeIds = await db.Follows.AsNoTracking()
            .Where(f => f.FollowerId == userId)
            .Select(f => f.FolloweeId)
            .Distinct()
            .ToListAsync(ct);

        if (followeeIds.Count == 0)
            return [];

        var mutualIds = (await db.Follows.AsNoTracking()
            .Where(f => f.FolloweeId == userId && followeeIds.Contains(f.FollowerId))
            .Select(f => f.FollowerId)
            .Distinct()
            .ToListAsync(ct)).ToHashSet();

        var now = DateTime.UtcNow;
        var eligible = db.Posts.AsNoTracking().Where(p => p.ProfileId != userId &&
            p.Privacy == PrivacyLevel.Public && p.Profile.PrivacyLevel == PrivacyLevel.Public &&
            !p.IsNSFW && !p.IsArchived && p.DeletedDayExpiredAt == null &&
            (!p.Profile.IsBanned || (p.Profile.BannedUntil != null && p.Profile.BannedUntil <= now)));

        var oneHop = await eligible
            .Where(p => followeeIds.Contains(p.ProfileId))
            .OrderByDescending(p => mutualIds.Contains(p.ProfileId))
            .ThenByDescending(p => p.CreatedAt)
            .ThenBy(p => p.Id)
            .Take(limit)
            .Select(p => new { p.Id, p.ProfileId, p.CreatedAt })
            .ToListAsync(ct);

        var scores = new Dictionary<Guid, double>();
        foreach (var post in oneHop)
        {
            var baseScore = mutualIds.Contains(post.ProfileId) ? 2.0 : 1.0;
            var recency = Math.Exp(-Math.Max(0, (now - post.CreatedAt).TotalHours) / 48.0);
            scores[post.Id] = baseScore + recency;
        }

        // 2-hop: posts liked or reposted by followees/mutuals in the last 72h.
        var friendIds = mutualIds.Count > 0 ? mutualIds.ToList() : followeeIds;
        var since = now.AddHours(-72);
        var eligibleIds = eligible.Select(p => p.Id);

        var reactionHits = await db.Reactions.AsNoTracking()
            .Where(r => r.PostId != null && r.CreatedAt >= since &&
                        friendIds.Contains(r.ProfileId) && eligibleIds.Contains(r.PostId.Value))
            .GroupBy(r => r.PostId!.Value)
            .Select(g => new { PostId = g.Key, Weight = g.Count() })
            .OrderByDescending(x => x.Weight)
            .Take(limit)
            .ToListAsync(ct);

        var repostHits = await db.Reposts.AsNoTracking()
            .Where(rp => rp.CreatedAt >= since &&
                         friendIds.Contains(rp.ProfileId) && eligibleIds.Contains(rp.OriginalPostId))
            .GroupBy(rp => rp.OriginalPostId)
            .Select(g => new { PostId = g.Key, Weight = g.Count() * 2 })
            .OrderByDescending(x => x.Weight)
            .Take(limit)
            .ToListAsync(ct);

        foreach (var hit in reactionHits.Concat(repostHits))
        {
            var boost = Math.Min(0.8, 0.25 * Math.Log(1.0 + hit.Weight));
            scores[hit.PostId] = scores.TryGetValue(hit.PostId, out var existing)
                ? existing + boost
                : 0.5 + boost;
        }

        var result = scores
            .Select(kv => new GraphCandidate(kv.Key, kv.Value))
            .OrderByDescending(c => c.Score)
            .ThenBy(c => c.PostId)
            .Take(limit)
            .ToArray();

        if (redis is not null && result.Length > 0)
        {
            try
            {
                await redis.GetDatabase()
                    .StringSetAsync(cacheKey, JsonSerializer.Serialize(result), CacheTtl)
                    .WaitAsync(ct);
            }
            catch (RedisException) { /* Non-fatal cache write failure. */ }
        }

        return result;
    }
}
