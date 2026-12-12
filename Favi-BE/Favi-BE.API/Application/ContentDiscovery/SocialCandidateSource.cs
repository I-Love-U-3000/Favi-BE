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
}
