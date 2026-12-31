using Favi_BE.Data;
using Favi_BE.Models.Entities;
using Favi_BE.Models.Enums;
using Favi_BE.Modules.ContentDiscovery.Application.Feed;
using Microsoft.EntityFrameworkCore;

namespace Favi_BE.API.Application.ContentDiscovery;

public sealed class SocialCandidateSource(AppDbContext db, CandidateFilter filter)
{
    public Task<List<Guid>> GetAsync(Guid userId, int limit, CancellationToken ct) => filter.Eligible(userId)
        .Where(p => db.Follows.Any(f => f.FollowerId == userId && f.FolloweeId == p.ProfileId))
        .OrderByDescending(p => p.CreatedAt).ThenBy(p => p.Id).Take(limit).Select(p => p.Id).ToListAsync(ct);

    /// <summary>
    /// Computes social candidate scores combining 1-hop follow/mutual/interaction affinity
    /// and 2-hop friend engagement (likes, comments, reposts), strictly filtered for privacy.
    /// </summary>
    public async Task<Dictionary<Guid, double>> GetWithScoresAsync(
        Guid userId, TasteFeedOptions options, CancellationToken ct)
    {
        if (!options.EnableFriendAffinity && !options.EnableFriendActivityCandidates)
        {
            var legacyIds = await GetAsync(userId, options.SocialCandidates, ct);
            return legacyIds.ToDictionary(id => id, _ => 1.0);
        }

        var followeeIds = await db.Follows.AsNoTracking()
            .Where(f => f.FollowerId == userId)
            .Select(f => f.FolloweeId)
            .Distinct()
            .ToListAsync(ct);

        if (followeeIds.Count == 0)
            return new Dictionary<Guid, double>();

        var mutualIds = (await db.Follows.AsNoTracking()
            .Where(f => f.FolloweeId == userId && followeeIds.Contains(f.FollowerId))
            .Select(f => f.FollowerId)
            .Distinct()
            .ToListAsync(ct)).ToHashSet();

        // 1-hop followee posts, prioritizing mutual friends then recency.
        var oneHopPosts = await filter.Eligible(userId)
            .Where(p => followeeIds.Contains(p.ProfileId))
            .OrderByDescending(p => mutualIds.Contains(p.ProfileId))
            .ThenByDescending(p => p.CreatedAt)
            .ThenBy(p => p.Id)
            .Take(options.SocialCandidates)
            .Select(p => new { p.Id, p.ProfileId })
            .ToListAsync(ct);

        Dictionary<Guid, int> interactionWeights = new();
        if (options.EnableFriendAffinity)
        {
            var windowStart = DateTime.UtcNow.AddDays(-Math.Max(1, options.FriendWindowDays));
            var likedAuthors = await db.Reactions.AsNoTracking()
                .Where(r => r.ProfileId == userId && r.PostId != null && r.CreatedAt >= windowStart &&
                            followeeIds.Contains(r.Post!.ProfileId))
                .GroupBy(r => r.Post!.ProfileId)
                .Select(g => new { AuthorId = g.Key, Count = g.Count() })
                .ToListAsync(ct);
            foreach (var row in likedAuthors)
                interactionWeights[row.AuthorId] = interactionWeights.GetValueOrDefault(row.AuthorId) + row.Count;

            var commentedAuthors = await db.Comments.AsNoTracking()
                .Where(c => c.ProfileId == userId && c.CreatedAt >= windowStart &&
                            followeeIds.Contains(c.Post.ProfileId))
                .GroupBy(c => c.Post.ProfileId)
                .Select(g => new { AuthorId = g.Key, Count = g.Count() })
                .ToListAsync(ct);
            foreach (var row in commentedAuthors)
                interactionWeights[row.AuthorId] = interactionWeights.GetValueOrDefault(row.AuthorId) + row.Count * 2;

            var repostedAuthors = await db.Reposts.AsNoTracking()
                .Where(rp => rp.ProfileId == userId && rp.CreatedAt >= windowStart &&
                             followeeIds.Contains(rp.OriginalPost.ProfileId))
                .GroupBy(rp => rp.OriginalPost.ProfileId)
                .Select(g => new { AuthorId = g.Key, Count = g.Count() })
                .ToListAsync(ct);
            foreach (var row in repostedAuthors)
                interactionWeights[row.AuthorId] = interactionWeights.GetValueOrDefault(row.AuthorId) + row.Count * 2;
        }

        var scores = new Dictionary<Guid, double>();
        foreach (var post in oneHopPosts)
        {
            if (!options.EnableFriendAffinity)
            {
                scores[post.Id] = 1.0;
                continue;
            }

            const double baseFollow = 0.5;
            var mutualBonus = mutualIds.Contains(post.ProfileId) ? 0.25 : 0.0;
            var interactions = interactionWeights.GetValueOrDefault(post.ProfileId);
            var affinityBonus = interactions > 0
                ? 0.25 * Math.Min(1.0, Math.Log(1.0 + interactions) / Math.Log(11.0))
                : 0.0;
            scores[post.Id] = Math.Min(1.0, baseFollow + mutualBonus + affinityBonus);
        }

        // 2-hop friend activity: eligible posts liked, commented on, or reposted by mutuals (or followees).
        if (options.EnableFriendActivityCandidates && options.FriendActivityCandidates > 0)
        {
            var friendIds = mutualIds.Count > 0 ? mutualIds.ToList() : followeeIds;
            var activitySince = DateTime.UtcNow.AddHours(-Math.Max(1, options.FriendActivityHours));
            var eligibleIds = filter.Eligible(userId).Select(p => p.Id);

            var reactionHits = await db.Reactions.AsNoTracking()
                .Where(r => r.PostId != null && r.CreatedAt >= activitySince &&
                            friendIds.Contains(r.ProfileId) && eligibleIds.Contains(r.PostId.Value))
                .GroupBy(r => r.PostId!.Value)
                .Select(g => new { PostId = g.Key, Weight = g.Count() })
                .OrderByDescending(x => x.Weight)
                .Take(options.FriendActivityCandidates)
                .ToListAsync(ct);

            var commentHits = await db.Comments.AsNoTracking()
                .Where(c => c.CreatedAt >= activitySince &&
                            friendIds.Contains(c.ProfileId) && eligibleIds.Contains(c.PostId))
                .GroupBy(c => c.PostId)
                .Select(g => new { PostId = g.Key, Weight = g.Count() * 2 })
                .OrderByDescending(x => x.Weight)
                .Take(options.FriendActivityCandidates)
                .ToListAsync(ct);

            var repostHits = await db.Reposts.AsNoTracking()
                .Where(rp => rp.CreatedAt >= activitySince &&
                             friendIds.Contains(rp.ProfileId) && eligibleIds.Contains(rp.OriginalPostId))
                .GroupBy(rp => rp.OriginalPostId)
                .Select(g => new { PostId = g.Key, Weight = g.Count() * 2 })
                .OrderByDescending(x => x.Weight)
                .Take(options.FriendActivityCandidates)
                .ToListAsync(ct);

            var friendWeights = new Dictionary<Guid, int>();
            foreach (var hit in reactionHits.Concat(commentHits).Concat(repostHits))
                friendWeights[hit.PostId] = friendWeights.GetValueOrDefault(hit.PostId) + hit.Weight;

            foreach (var (postId, weight) in friendWeights
                .OrderByDescending(kv => kv.Value)
                .ThenBy(kv => kv.Key)
                .Take(options.FriendActivityCandidates))
            {
                var engagement = Math.Min(0.6, 0.35 * Math.Log(1.0 + weight));
                if (scores.TryGetValue(postId, out var existing))
                    scores[postId] = Math.Min(1.0, existing + engagement * 0.5);
                else
                    scores[postId] = engagement;
            }
        }

        return scores;
    }
}
