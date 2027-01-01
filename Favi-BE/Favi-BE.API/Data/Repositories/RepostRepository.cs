using Favi_BE.API.Models.Entities;
using Favi_BE.Interfaces.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Favi_BE.Data.Repositories
{
    public class RepostRepository : GenericRepository<Repost>, IRepostRepository
    {
        public RepostRepository(AppDbContext context) : base(context)
        {
        }

        public async Task<Repost?> GetRepostAsync(Guid profileId, Guid originalPostId)
        {
            return await _dbSet
                .FirstOrDefaultAsync(r => r.ProfileId == profileId && r.OriginalPostId == originalPostId);
        }

        public async Task<IEnumerable<Repost>> GetRepostsByProfileAsync(Guid profileId, int skip, int take)
        {
            return await _dbSet
                .Where(r => r.ProfileId == profileId)
                .OrderByDescending(r => r.CreatedAt)
                .Skip(skip)
                .Take(take)
                .Include(r => r.OriginalPost)
                .ThenInclude(p => p.Profile)
                .Include(r => r.OriginalPost)
                .ThenInclude(p => p.PostMedias)
                .Include(r => r.Profile)
                .Include(r => r.Comments)
                .Include(r => r.Reactions)
                .ToListAsync();
        }

        public async Task<int> GetRepostCountAsync(Guid postId)
        {
            return await _dbSet
                .CountAsync(r => r.OriginalPostId == postId);
        }

        public async Task<Dictionary<Guid, int>> GetRepostCountsAsync(IEnumerable<Guid> postIds, CancellationToken ct = default)
        {
            var ids = postIds.Distinct().ToList();
            if (ids.Count == 0)
                return new Dictionary<Guid, int>();

            return await _dbSet
                .Where(r => ids.Contains(r.OriginalPostId))
                .GroupBy(r => r.OriginalPostId)
                .Select(g => new { PostId = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.PostId, x => x.Count, ct);
        }

        public async Task<bool> HasRepostedAsync(Guid profileId, Guid postId)
        {
            return await _dbSet
                .AnyAsync(r => r.ProfileId == profileId && r.OriginalPostId == postId);
        }

        public async Task<IEnumerable<Repost>> GetFeedRepostsAsync(Guid profileId, int skip, int take)
        {
            var followeeIds = await _context.Follows
                .Where(f => f.FollowerId == profileId)
                .Select(f => f.FolloweeId)
                .ToListAsync();

            var allProfileIds = followeeIds.Append(profileId);

            return await _dbSet
                .Where(r => allProfileIds.Contains(r.ProfileId))
                .OrderByDescending(r => r.CreatedAt)
                .Skip(skip)
                .Take(take)
                .Include(r => r.OriginalPost)
                .ThenInclude(p => p.Profile)
                .Include(r => r.OriginalPost)
                .ThenInclude(p => p.PostMedias)
                .Include(r => r.Profile)
                .Include(r => r.Comments)
                .Include(r => r.Reactions)
                .ToListAsync();
        }

        public async Task<Repost?> GetRepostByIdAsync(Guid repostId)
        {
            return await _dbSet
                .Where(r => r.Id == repostId)
                .Include(r => r.Profile)
                .Include(r => r.OriginalPost).ThenInclude(p => p.Profile)
                .Include(r => r.OriginalPost).ThenInclude(p => p.PostMedias)
                .Include(r => r.OriginalPost).ThenInclude(p => p.PostTags).ThenInclude(pt => pt.Tag)
                .Include(r => r.Comments)
                .Include(r => r.Reactions)
                .FirstOrDefaultAsync();
        }

        public async Task<(IEnumerable<Repost> Items, int Total)> GetRepostsByProfilePagedAsync(
            Guid profileId, int skip, int take)
        {
            var query = _dbSet
                .Where(r => r.ProfileId == profileId)
                .OrderByDescending(r => r.CreatedAt);

            var total = await query.CountAsync();

            var items = await query
                .Include(r => r.Profile)
                .Include(r => r.OriginalPost).ThenInclude(p => p.Profile)
                .Include(r => r.OriginalPost).ThenInclude(p => p.PostMedias)
                .Include(r => r.Comments)
                .Include(r => r.Reactions)
                .Skip(skip).Take(take)
                .ToListAsync();

            return (items, total);
        }
    }
}
