namespace Favi_BE.Modules.ContentDiscovery.Application.Feed;

public sealed class MmrReranker
{
    public IReadOnlyList<ScoredCandidate> Rank(IReadOnlyList<ScoredCandidate> scored, double lambda,
        int pageSize, int explorationSlots)
    {
        var remaining = scored.ToList();
        var selected = new List<ScoredCandidate>();
        var redundancy = remaining.ToDictionary(p => p.Candidate.Id, _ => double.NegativeInfinity);
        while (remaining.Count > 0)
        {
            var position = selected.Count % pageSize;
            var page = selected.Skip(selected.Count - position).ToList();
            var needed = Math.Max(0, Math.Min(explorationSlots, pageSize) - page.Count(p => p.Candidate.Exploration));
            var available = remaining.Count(p => p.Candidate.Exploration);
            var reserve = needed > 0 && pageSize - position <= needed && available > 0;
            var pool = reserve ? remaining.Where(p => p.Candidate.Exploration) : remaining;
            if (explorationSlots > 0 && needed == 0 && remaining.Count(p => !p.Candidate.Exploration) >= pageSize - position)
                pool = remaining.Where(p => !p.Candidate.Exploration);
            var next = pool.OrderByDescending(p => lambda * p.Score - (1 - lambda) *
                (selected.Count == 0 ? 0 : redundancy[p.Candidate.Id]))
                .First();
            selected.Add(next);
            remaining.Remove(next);
            foreach (var candidate in remaining)
                redundancy[candidate.Candidate.Id] = Math.Max(redundancy[candidate.Candidate.Id],
                    FeedScorer.Cosine(candidate.Candidate.Embedding, next.Candidate.Embedding));
        }
        return selected;
    }
}
