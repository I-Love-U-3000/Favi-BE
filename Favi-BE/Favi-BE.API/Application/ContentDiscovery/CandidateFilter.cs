using Favi_BE.Data;
using Favi_BE.Models.Entities;
using Favi_BE.Models.Enums;
using Favi_BE.Modules.ContentDiscovery.Application.Feed;
using Microsoft.EntityFrameworkCore;

namespace Favi_BE.API.Application.ContentDiscovery;

public sealed class CandidateFilter(AppDbContext db)
{
    public IQueryable<Post> Eligible(Guid userId)
    {
        var now = DateTime.UtcNow;
        return db.Posts.AsNoTracking().Where(p => p.ProfileId != userId && !p.IsArchived &&
            p.DeletedDayExpiredAt == null && !p.IsNSFW &&
            (!p.Profile.IsBanned || (p.Profile.BannedUntil != null && p.Profile.BannedUntil <= now)) &&
            db.Profiles.Any(v => v.Id == userId && (!v.IsBanned || (v.BannedUntil != null && v.BannedUntil <= now))) &&
            (p.Privacy == PrivacyLevel.Public || (p.Privacy == PrivacyLevel.Followers &&
                db.Follows.Any(f => f.FollowerId == userId && f.FolloweeId == p.ProfileId))) &&
            !db.Reactions.Any(r => r.ProfileId == userId && r.PostId == p.Id &&
                (r.Type == ReactionType.Like || r.Type == ReactionType.Love)));
    }

    public Task<List<FeedCandidate>> ApplyAsync(Guid userId, IEnumerable<Guid> ids, CancellationToken ct)
    {
        var distinct = ids.Distinct().ToArray();
        return Eligible(userId).Where(p => distinct.Contains(p.Id))
            .Select(p => new FeedCandidate(p.Id, p.CreatedAt, new float[0], false, false, 0, null)).ToListAsync(ct);
    }
}
