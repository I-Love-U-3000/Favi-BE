using Favi_BE.Data;
using Favi_BE.Models.Entities;
using Favi_BE.Models.Enums;
using Favi_BE.Modules.ContentDiscovery.Application.Feed;
using Microsoft.EntityFrameworkCore;

namespace Favi_BE.API.Application.ContentDiscovery;

public sealed class ExplorationCandidateSource(CandidateFilter filter, FeedImpressions impressions)
{
    public async Task<IReadOnlyList<Guid>> GetAsync(Guid userId, TasteFeedOptions options, CancellationToken ct)
    {
        var recent = DateTime.UtcNow.AddHours(-options.RecentHours);
        // Scan the eligible catalog in bounded batches: old, unseen posts must remain eligible too.
        var result = new List<Guid>();
        var offset = 0;
        while (result.Count < options.ExplorationCandidates)
        {
            var rows = await filter.Eligible(userId).OrderByDescending(p => p.CreatedAt).ThenBy(p => p.Id)
                .Skip(offset).Take(256).Select(p => new { p.Id, p.CreatedAt }).ToListAsync(ct);
            if (rows.Count == 0) break;
            var counts = await impressions.ReadAsync(rows.Select(p => p.Id).ToArray(), ct);
            result.AddRange(rows.Where(p => p.CreatedAt > recent || counts.Counts[p.Id] < options.LowImpressions)
                .Select(p => p.Id).Take(options.ExplorationCandidates - result.Count));
            offset += rows.Count;
        }
        return result;
    }
}
