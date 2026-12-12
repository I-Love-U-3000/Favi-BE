using Favi_BE.Modules.ContentDiscovery.Application.Feed;
using Favi_BE.Modules.ContentDiscovery.Domain.Taste;
using System.Net.Http.Json;

namespace Favi_BE.API.Application.ContentDiscovery;

public sealed class TasteCandidateSource(HttpClient client)
{
    private sealed record SearchItem(Guid PostId, double Score);
    private sealed record SearchResponse(List<SearchItem> Items);
    private sealed record EmbeddingItem(Guid PostId, float[] Vector);
    private sealed record EmbeddingResponse(List<EmbeddingItem> Items);

    public async Task<IReadOnlyList<Guid>> GetAsync(IReadOnlyList<TasteCluster> clusters, int limit, CancellationToken ct)
    {
        var quotas = clusters.Select(c => (int)Math.Floor(c.Weight * limit)).ToArray();
        foreach (var i in Enumerable.Range(0, clusters.Count).OrderByDescending(i => clusters[i].Weight * limit - quotas[i])
                     .Take(limit - quotas.Sum())) quotas[i]++;
        var vectors = clusters.Select((c, i) => new { vector = c.Centroid, limit = quotas[i] }).Where(v => v.limit > 0);
        using var response = await client.PostAsJsonAsync("/search/multi", new { vectors, excludeIds = Array.Empty<Guid>() }, ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<SearchResponse>(ct))!.Items.Select(p => p.PostId).Distinct().ToList();
    }

    public async Task<Dictionary<Guid, float[]>> EmbeddingsAsync(IReadOnlyList<Guid> ids, CancellationToken ct)
    {
        if (ids.Count == 0) return [];
        using var response = await client.PostAsJsonAsync("/embed/posts", new { postIds = ids }, ct);
        response.EnsureSuccessStatusCode();
        var result = (await response.Content.ReadFromJsonAsync<EmbeddingResponse>(ct))!.Items;
        return result.Where(p => p.Vector.Length == 512 && p.Vector.All(float.IsFinite) && p.Vector.Any(x => x != 0))
            .ToDictionary(p => p.PostId, p => p.Vector);
    }
}
