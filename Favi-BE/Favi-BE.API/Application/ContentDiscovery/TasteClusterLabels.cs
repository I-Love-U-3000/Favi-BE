using Favi_BE.Data;
using Favi_BE.Modules.ContentDiscovery.Domain.Taste;
using Microsoft.EntityFrameworkCore;

namespace Favi_BE.API.Application.ContentDiscovery;

public static class TasteClusterLabels
{
    private static readonly Dictionary<string, string> Labels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["travel"] = "Du lịch & thiên nhiên", ["nature"] = "Du lịch & thiên nhiên",
        ["landscape"] = "Du lịch & thiên nhiên", ["food"] = "Ẩm thực",
        ["fashion"] = "Thời trang", ["art"] = "Nghệ thuật", ["architecture"] = "Kiến trúc",
        ["animal"] = "Động vật", ["animals"] = "Động vật", ["pets"] = "Thú cưng",
        ["sport"] = "Thể thao", ["sports"] = "Thể thao", ["fitness"] = "Thể thao",
        ["technology"] = "Công nghệ", ["music"] = "Âm nhạc", ["portrait"] = "Chân dung"
    };

    public static string FromTags(IEnumerable<string> tags)
    {
        var tag = tags.Select(t => t.Trim().TrimStart('#').ToLowerInvariant()).Where(t => t.Length > 0)
            .GroupBy(t => t).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => g.Key).FirstOrDefault();
        return tag is null ? "Khám phá" : Labels.GetValueOrDefault(tag) ?? char.ToUpperInvariant(tag[0]) + tag[1..];
    }

    public static async Task<string> ResolveAsync(AppDbContext db, TasteCandidateSource vectors,
        float[] centroid, CancellationToken ct)
    {
        var probe = TasteProfile.CreateWithCluster(Guid.NewGuid(), "image", centroid, "");
        var ids = (await vectors.GetAsync(probe.Clusters.ToArray(), 10, ct)).ToArray();
        var tags = await db.Posts.AsNoTracking().Where(p => ids.Contains(p.Id) && !p.IsNSFW &&
                !p.IsArchived && p.DeletedDayExpiredAt == null)
            .SelectMany(p => p.PostTags.Select(t => t.Tag.Name)).ToListAsync(ct);
        return FromTags(tags);
    }

    public static async Task FillAsync(TasteProfile profile, AppDbContext db, TasteCandidateSource vectors,
        CancellationToken ct, bool partOfMutation = true)
    {
        var names = new Dictionary<Guid, string>();
        foreach (var cluster in profile.Clusters.Where(c => string.IsNullOrWhiteSpace(c.Label)))
            names[cluster.Id] = await ResolveAsync(db, vectors, cluster.Centroid, ct);
        profile.NameMissingClusters(names, partOfMutation);
    }
}
