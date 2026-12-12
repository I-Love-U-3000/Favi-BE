using System.Net.Http.Json;
using System.Text.Json;
using Favi_BE.Data;
using Favi_BE.Models.Dtos;
using Favi_BE.Models.Enums;
using Favi_BE.Modules.ContentDiscovery.Application.Contracts;
using Favi_BE.Modules.ContentDiscovery.Application.Onboarding;
using Favi_BE.Modules.ContentDiscovery.Domain.Taste;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace Favi_BE.API.Application.ContentDiscovery;

public sealed class TasteOnboarding(
    AppDbContext db, ITasteProfileRepository repository, IConnectionMultiplexer redis,
    HttpClient http, IOptions<VectorIndexOptions> options, IWebHostEnvironment environment) : ITasteOnboarding
{
    private const string CacheKey = "taste:onboarding:centroids";
    public sealed record VectorItem(Guid PostId, float[] Vector);
    public sealed record VectorSample(VectorItem[] Items);
    public sealed record GridEntry(Guid PostId, string MediaUrl, int GroupIndex, float[] Vector);
    public sealed record CachedGrid(float[][] Centroids, GridEntry[] Images);

    private async Task<Dictionary<Guid, string>> EligibleAsync(Guid[] ids, CancellationToken ct)
    {
        var catalogPath = Path.Combine(environment.ContentRootPath, "seed", "catalogs", "real-posts-catalog.json");
        using var catalog = JsonDocument.Parse(await File.ReadAllTextAsync(catalogPath, ct));
        var urls = catalog.RootElement.EnumerateArray()
            .Where(p => p.TryGetProperty("eval_eligible", out var eligible) && eligible.ValueKind == JsonValueKind.True &&
                        p.TryGetProperty("is_nsfw", out var nsfw) && nsfw.ValueKind == JsonValueKind.False)
            .Select(p => p.GetProperty("local_path").GetString()!).ToArray();
        var now = DateTime.UtcNow;
        return await db.Posts.AsNoTracking().Where(p => ids.Contains(p.Id) &&
                p.Privacy == PrivacyLevel.Public && p.Profile.PrivacyLevel == PrivacyLevel.Public &&
                !p.IsNSFW && !p.IsArchived && p.DeletedDayExpiredAt == null &&
                (!p.Profile.IsBanned || (p.Profile.BannedUntil != null && p.Profile.BannedUntil <= now)) &&
                p.PostMedias.Any(m => urls.Contains(m.Url)))
            .Select(p => new { p.Id, Url = p.PostMedias.Where(m => urls.Contains(m.Url))
                .OrderBy(m => m.Position).Select(m => m.Url).First() })
            .ToDictionaryAsync(p => p.Id, p => p.Url, ct);
    }

    private async Task<CachedGrid> LoadAsync(CancellationToken ct)
    {
        var cache = redis.GetDatabase();
        var token = Guid.NewGuid().ToString();
        var deadline = DateTime.UtcNow.AddSeconds(50);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var cached = await cache.StringGetAsync(CacheKey).WaitAsync(ct);
            if (cached.HasValue) return JsonSerializer.Deserialize<CachedGrid>((string)cached!)!;
            if (await cache.StringSetAsync(CacheKey + ":lock", token, TimeSpan.FromSeconds(120), When.NotExists).WaitAsync(ct))
                break;
            if (DateTime.UtcNow >= deadline) throw new HttpRequestException("Onboarding initialization is busy.");
            await Task.Delay(250, ct);
        }
        try
        {
            // Another replica may have completed between the first read and lock acquisition.
            var cached = await cache.StringGetAsync(CacheKey).WaitAsync(ct);
            if (cached.HasValue) return JsonSerializer.Deserialize<CachedGrid>((string)cached!)!;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(90));
            var sample = await http.GetFromJsonAsync<VectorSample>(
                new Uri(new Uri(options.Value.BaseUrl), "/vectors/sample?limit=3000"), timeout.Token)
                ?? throw new HttpRequestException("Vector sample is missing.");
            VectorItem[] vectors;
            float[][] centroids;
            try
            {
                vectors = sample.Items.OrderBy(p => p.PostId).DistinctBy(p => p.PostId)
                    .Select(p => new VectorItem(p.PostId, OnboardingKMeans.Normalize(p.Vector))).ToArray();
                centroids = OnboardingKMeans.Fit(vectors.Select(p => p.Vector).ToArray());
            }
            catch (ArgumentException)
            { throw new HttpRequestException("Vector sample is invalid or lacks eight distinct directions."); }
            var eligible = await EligibleAsync(vectors.Select(p => p.PostId).ToArray(), ct);
            var used = new HashSet<Guid>();
            var images = new List<GridEntry>();
            for (var group = 0; group < 8; group++)
            {
                var nearest = vectors.Where(p => eligible.ContainsKey(p.PostId) && !used.Contains(p.PostId))
                    .OrderBy(p => OnboardingKMeans.Distance(p.Vector, centroids[group])).ThenBy(p => p.PostId)
                    .Take(3).ToArray();
                if (nearest.Length != 3) throw new HttpRequestException("Not enough eligible onboarding images.");
                foreach (var item in nearest)
                {
                    used.Add(item.PostId);
                    images.Add(new(item.PostId, eligible[item.PostId], group, item.Vector));
                }
            }
            var result = new CachedGrid(centroids, images.ToArray());
            await cache.StringSetAsync(CacheKey, JsonSerializer.Serialize(result), TimeSpan.FromHours(24)).WaitAsync(ct);
            return result;
        }
        finally
        {
            await cache.ScriptEvaluateAsync(
                "if redis.call('get', KEYS[1]) == ARGV[1] then return redis.call('del', KEYS[1]) else return 0 end",
                new RedisKey[] { CacheKey + ":lock" }, new RedisValue[] { token });
        }
    }

    public async Task<IReadOnlyList<OnboardingImage>> GridAsync(CancellationToken ct)
    {
        var grid = await LoadAsync(ct);
        var visible = await EligibleAsync(grid.Images.Select(p => p.PostId).ToArray(), ct);
        if (grid.Images.Any(p => !visible.ContainsKey(p.PostId)))
        {
            // Invalidate only this snapshot, preserving a newer grid published by another replica.
            await redis.GetDatabase().ScriptEvaluateAsync(
                "if redis.call('get', KEYS[1]) == ARGV[1] then return redis.call('del', KEYS[1]) else return 0 end",
                new RedisKey[] { CacheKey }, new RedisValue[] { JsonSerializer.Serialize(grid) }).WaitAsync(ct);
            throw new HttpRequestException("Onboarding grid has unavailable images; retry after cache refresh.");
        }
        return grid.Images.Select(p => new OnboardingImage(p.PostId, visible[p.PostId], p.GroupIndex)).ToArray();
    }

    public async Task<TasteProfile> SubmitAsync(Guid userId, Guid[]? postIds, CancellationToken ct)
    {
        if (postIds is null || postIds.Length is < 6 or > 10 || postIds.Distinct().Count() != postIds.Length ||
            postIds.Contains(Guid.Empty)) throw new ArgumentException("Select 6–10 distinct images from the grid.");
        var grid = await LoadAsync(ct);
        var selected = grid.Images.Where(p => postIds.Contains(p.PostId)).ToArray();
        if (selected.Length != postIds.Length || (await EligibleAsync(postIds, ct)).Count != postIds.Length)
            throw new ArgumentException("Selected images are no longer in the eligible grid.");
        var embeddings = selected.Select(p => p.Vector).ToArray();
        var profile = await repository.FindForUpdateAsync(userId, ct);
        if (profile is null)
        {
            profile = TasteProfile.CreateFromOnboarding(userId, embeddings, grid.Centroids);
            repository.Add(profile);
        }
        else profile.ReplaceFromOnboarding(embeddings, grid.Centroids);
        await TasteClusterLabels.FillAsync(profile, db, new TasteCandidateSource(http), ct);
        await repository.SaveChangesAsync(ct);
        return profile;
    }

    public async Task<bool> CompletedAsync(Guid userId, CancellationToken ct)
        => await repository.ReadAsync(userId, ct) is not null;
}
