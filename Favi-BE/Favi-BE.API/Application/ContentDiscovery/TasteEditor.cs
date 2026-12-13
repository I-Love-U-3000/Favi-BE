using System.Net.Http.Json;
using Favi_BE.Data;
using Favi_BE.Models.Enums;
using Favi_BE.Modules.ContentDiscovery.Application.Contracts;
using Favi_BE.Modules.ContentDiscovery.Application.Onboarding;
using Favi_BE.Modules.ContentDiscovery.Domain.Taste;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Favi_BE.API.Application.ContentDiscovery;

public sealed class TasteEditor(AppDbContext db, ITasteProfileRepository profiles,
    TasteCandidateSource vectors, HttpClient http, IOptions<TasteLikeOptions> settings) : ITasteEditor
{
    private sealed record TextEmbedding(float[] Vector);
    private sealed record SearchItem(Guid PostId, double Score);
    private sealed record SearchResult(SearchItem[] Items);

    private Task<Dictionary<Guid, string>> VisibleImagesAsync(Guid userId, Guid[] ids, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        return db.Posts.AsNoTracking().Where(p => ids.Contains(p.Id) && !p.IsArchived &&
                p.DeletedDayExpiredAt == null && !p.IsNSFW &&
                (!p.Profile.IsBanned || (p.Profile.BannedUntil != null && p.Profile.BannedUntil <= now)) &&
                db.Profiles.Any(v => v.Id == userId && (!v.IsBanned || (v.BannedUntil != null && v.BannedUntil <= now))) &&
                (p.ProfileId == userId ||
                    ((p.Profile.PrivacyLevel == PrivacyLevel.Public ||
                        (p.Profile.PrivacyLevel == PrivacyLevel.Followers &&
                         db.Follows.Any(f => f.FollowerId == userId && f.FolloweeId == p.ProfileId))) &&
                     (p.Privacy == PrivacyLevel.Public || (p.Privacy == PrivacyLevel.Followers &&
                         db.Follows.Any(f => f.FollowerId == userId && f.FolloweeId == p.ProfileId))))) &&
                p.PostMedias.Any(m => new[] { "jpg", "jpeg", "png", "webp", "gif", "avif" }.Contains(m.Format.ToLower())))
            .Select(p => new { p.Id, Url = p.PostMedias.Where(m => new[] { "jpg", "jpeg", "png", "webp", "gif", "avif" }.Contains(m.Format.ToLower()))
                .OrderBy(m => m.Position).Select(m => m.Url).First() })
            .ToDictionaryAsync(p => p.Id, p => p.Url, ct);
    }

    public async Task<TasteProfileView> ReadAsync(Guid userId, CancellationToken ct)
    {
        var profile = await profiles.ReadAsync(userId, ct);
        if (profile is null) return new(userId, 0, []);
        if (profile.Clusters.Any(c => string.IsNullOrWhiteSpace(c.Label)))
        {
            profile = await profiles.FindForUpdateAsync(userId, ct)
                ?? throw new HttpRequestException("Taste profile disappeared during backfill.");
            await TasteClusterLabels.FillAsync(profile, db, vectors, ct, partOfMutation: false);
            await profiles.SaveChangesAsync(ct);
        }
        var clusters = new List<TasteClusterView>();
        foreach (var cluster in profile.Clusters)
        {
            var images = new List<TasteImage>();
            var excluded = new HashSet<Guid>();
            while (images.Count < 3)
            {
                // Page through nearest neighbours so hidden posts cannot displace valid representatives.
                if (excluded.Count > 10000) throw new HttpRequestException("Representative search limit exceeded.");
                using var response = await http.PostAsJsonAsync("/search/multi", new {
                    vectors = new[] { new { vector = cluster.Centroid, limit = 1000 } }, excludeIds = excluded.ToArray()
                }, ct);
                response.EnsureSuccessStatusCode();
                var result = await response.Content.ReadFromJsonAsync<SearchResult>(ct)
                    ?? throw new HttpRequestException("Missing representative search result.");
                var items = result.Items.OrderByDescending(p => p.Score).ThenBy(p => p.PostId)
                    .Where(p => excluded.Add(p.PostId)).ToArray();
                if (items.Length == 0) break;
                var visible = await VisibleImagesAsync(userId, items.Select(p => p.PostId).ToArray(), ct);
                images.AddRange(items.Where(p => visible.ContainsKey(p.PostId)).Take(3 - images.Count)
                    .Select(p => new TasteImage(p.PostId, visible[p.PostId])));
                if (items.Length < 1000) break;
            }
            clusters.Add(new(cluster.Id, cluster.Weight, cluster.Locked, cluster.Label,
                cluster.Source, cluster.UpdatedAt, images));
        }
        return new(profile.ProfileId, profile.Version, clusters);
    }

    public async Task<TasteProfile> EditAsync(EditTasteCommand command, CancellationToken ct)
    {
        Validate(command);
        var profile = await profiles.FindForUpdateAsync(command.UserId, ct);
        if (command.Edit is TasteEdit.Delete or TasteEdit.Patch or TasteEdit.AddImages)
        {
            if (profile is null || !profile.Clusters.Any(c => c.Id == command.ClusterId))
                throw new TasteEditException(404, "TASTE_CLUSTER_NOT_FOUND", "Không tìm thấy cụm gu.");
            if (command.Edit == TasteEdit.AddImages)
            {
                if (profile.Clusters.Single(c => c.Id == command.ClusterId).Locked)
                    throw new TasteEditException(409, "TASTE_CLUSTER_LOCKED", "Cụm gu đã khóa.");
                profile.BlendCluster(command.ClusterId, await ImageMeanAsync(command.UserId, command.PostIds!, ct), settings.Value.Alpha);
            }
            else if (command.Edit == TasteEdit.Delete)
            {
                if (profile.Clusters.Count == 1)
                    throw new TasteEditException(409, "TASTE_LAST_CLUSTER", "Không thể xóa cụm gu cuối cùng.");
                profile.Remove(command.ClusterId);
            }
            else
            {
                profile.PatchCluster(command.ClusterId, command.Label, command.Locked);
            }
        }
        else
        {
            if (profile?.Clusters.Count >= 5)
                throw new TasteEditException(409, "TASTE_PROFILE_FULL", "Hồ sơ đã có 5 cụm gu.");
            float[] centroid;
            var source = command.Edit == TasteEdit.Images ? "image" : "keyword";
            if (command.Edit == TasteEdit.Images)
            {
                centroid = NormalizeEmbedding(await ImageMeanAsync(command.UserId, command.PostIds!, ct));
            }
            else
            {
                using var response = await http.PostAsJsonAsync("/embed/text", new { text = command.Text!.Trim() }, ct);
                response.EnsureSuccessStatusCode();
                var embedding = await response.Content.ReadFromJsonAsync<TextEmbedding>(ct)
                    ?? throw new HttpRequestException("Missing text embedding.");
                centroid = NormalizeEmbedding(embedding.Vector);
            }
            var label = TasteProfile.UniqueLabel(command.Edit == TasteEdit.Keyword ? command.Text!.Trim()
                : await TasteClusterLabels.ResolveAsync(db, vectors, centroid, ct),
                profile?.Clusters.Select(c => c.Label) ?? []);
            if (profile is null)
            {
                profile = TasteProfile.CreateWithCluster(command.UserId, source, centroid, label);
                profiles.Add(profile);
            }
            else profile.AddCluster(source, centroid, label);
        }
        await profiles.SaveChangesAsync(ct);
        return profile;
    }

    public async Task<TasteMatchView> MatchAsync(Guid userId, Guid[]? postIds, CancellationToken ct)
    {
        Validate(new(userId, TasteEdit.Images, PostIds: postIds));
        var vector = NormalizeEmbedding(await ImageMeanAsync(userId, postIds!, ct));
        var profile = await profiles.ReadAsync(userId, ct);
        var nearest = profile?.Clusters.Where(c => !c.Locked)
            .Select(c => new { Cluster = c, Similarity = c.Centroid.Select((x, i) => (double)x * vector[i]).Sum() })
            .MaxBy(c => c.Similarity);
        return new(nearest?.Cluster.Id, nearest?.Cluster.Label, nearest?.Similarity, settings.Value.Tau);
    }

    private async Task<float[]> ImageMeanAsync(Guid userId, Guid[] ids, CancellationToken ct)
    {
        if ((await VisibleImagesAsync(userId, ids, ct)).Count != ids.Length)
            throw new TasteEditException(400, "INVALID_TASTE_INPUT", "Ảnh không tồn tại hoặc không khả dụng.");
        var embeddings = await vectors.EmbeddingsAsync(ids, ct);
        if (ids.Any(id => !embeddings.ContainsKey(id)))
            throw new TasteEditException(400, "INVALID_TASTE_INPUT", "Ảnh chưa có embedding hợp lệ.");
        var normalized = ids.Select(id => NormalizeEmbedding(embeddings[id])).ToArray();
        var mean = Enumerable.Range(0, 512).Select(i => (float)normalized.Average(v => (double)v[i])).ToArray();
        if (mean.All(x => x == 0))
            throw new TasteEditException(400, "INVALID_TASTE_INPUT", "Các ảnh không tạo được hướng gu.");
        return mean;
    }

    private static float[] NormalizeEmbedding(float[] vector)
    {
        try { return OnboardingKMeans.Normalize(vector); }
        catch (ArgumentException) { throw new HttpRequestException("Invalid upstream embedding."); }
    }

    public static void Validate(EditTasteCommand command)
    {
        var valid = command.Edit switch
        {
            TasteEdit.Delete => command.ClusterId != Guid.Empty,
            TasteEdit.Patch => command.ClusterId != Guid.Empty &&
                (command.Label is not null || command.Locked.HasValue) && (command.Label is null || command.Label.Length <= 40),
            TasteEdit.AddImages when command.ClusterId == Guid.Empty => false,
            TasteEdit.Images or TasteEdit.AddImages => command.PostIds is { Length: >= 1 and <= 10 } ids &&
                !ids.Contains(Guid.Empty) && ids.Distinct().Count() == ids.Length,
            TasteEdit.Keyword => !string.IsNullOrWhiteSpace(command.Text) && command.Text.Length <= 4096,
            _ => false
        };
        if (!valid) throw new TasteEditException(400, "INVALID_TASTE_INPUT", "Dữ liệu sửa gu không hợp lệ.");
    }
}
