using Favi_BE.BuildingBlocks.Domain;

namespace Favi_BE.Modules.ContentDiscovery.Domain.Taste;

public sealed class TasteProfile : Entity
{
    private readonly List<TasteCluster> _clusters = [];
    public Guid ProfileId { get; private set; }
    public IReadOnlyCollection<TasteCluster> Clusters => _clusters.AsReadOnly();
    public int Version { get; private set; } = 1;

    private TasteProfile() { }

    public static TasteProfile CreateFromLike(Guid profileId, float[] embedding)
    {
        if (profileId == Guid.Empty) throw new ArgumentException("Profile ID is required.", nameof(profileId));
        var profile = new TasteProfile { ProfileId = profileId };
        profile._clusters.Add(new TasteCluster("like", embedding, "", 1));
        return profile;
    }

    public static TasteProfile CreateWithCluster(Guid profileId, string source, float[] centroid, string label)
    {
        if (profileId == Guid.Empty) throw new ArgumentException("Profile ID is required.", nameof(profileId));
        var profile = new TasteProfile { ProfileId = profileId };
        profile._clusters.Add(new TasteCluster(source, centroid, label, 1));
        return profile;
    }

    public static TasteProfile CreateFromOnboarding(Guid profileId,
        IReadOnlyList<float[]> selectedEmbeddings, IReadOnlyList<float[]> globalCentroids)
    {
        if (profileId == Guid.Empty) throw new ArgumentException("Profile ID is required.", nameof(profileId));
        ArgumentNullException.ThrowIfNull(selectedEmbeddings);
        ArgumentNullException.ThrowIfNull(globalCentroids);
        if (selectedEmbeddings.Count is < 6 or > 10 || globalCentroids.Count != 8)
            throw new ArgumentException("Onboarding requires 6–10 selections and 8 global centroids.");
        var centers = globalCentroids.Select(TasteCluster.Normalize).ToArray();
        var vectors = selectedEmbeddings.Select(TasteCluster.Normalize).ToArray();
        var profile = new TasteProfile { ProfileId = profileId };
        foreach (var group in vectors.GroupBy(v => Enumerable.Range(0, 8)
                     .MaxBy(i => centers[i].Select((x, j) => (double)x * v[j]).Sum())))
        {
            var mean = Enumerable.Range(0, 512).Select(i => (float)group.Average(v => (double)v[i])).ToArray();
            profile._clusters.Add(new TasteCluster("onboarding", mean, "", (double)group.Count() / vectors.Length));
        }
        while (profile._clusters.Count > 5) profile.MergeClosestUnlocked();
        profile.NormalizeWeights(false);
        return profile;
    }

    public void ReplaceFromOnboarding(IReadOnlyList<float[]> selectedEmbeddings,
        IReadOnlyList<float[]> globalCentroids)
    {
        var replacement = CreateFromOnboarding(ProfileId, selectedEmbeddings, globalCentroids);
        _clusters.Clear();
        _clusters.AddRange(replacement.Clusters);
        Version++;
    }

    public void ApplyLike(float[] embedding, double alpha = 0.2, double tau = 0.55)
    {
        var vector = TasteCluster.Normalize(embedding);
        if (!double.IsFinite(alpha) || alpha is <= 0 or > 1 || !double.IsFinite(tau) || tau is < -1 or > 1)
            throw new ArgumentException("Invalid EMA alpha or cosine threshold.");
        var nearest = _clusters.MaxBy(c => c.Similarity(vector))!;
        if (nearest.Similarity(vector) >= tau)
        {
            if (nearest.Locked) return;
            nearest.Update(nearest.Blend(vector, alpha), nearest.Weight + 0.05);
        }
        else
        {
            // No automatic change may consume a locked cluster or its reserved weight.
            if (_clusters.All(c => c.Locked) || (_clusters.Count == 5 && _clusters.Count(c => !c.Locked) < 2)) return;
            if (_clusters.Count == 5) MergeClosestUnlocked();
            _clusters.Add(new TasteCluster("like", vector, "", 0.05));
        }
        NormalizeWeights(true);
        Version++;
    }

    public void AddCluster(string source, float[] centroid, string label)
    {
        var cluster = new TasteCluster(source, centroid, label, 1d / (_clusters.Count + 1));
        if (_clusters.Count == 5)
        {
            if (_clusters.Count(c => !c.Locked) < 2) throw new InvalidOperationException("No unlocked pair can be merged.");
            MergeClosestUnlocked();
        }
        _clusters.Add(cluster);
        NormalizeWeights(true);
        Version++;
    }

    public void BlendCluster(Guid id, float[] mean, double alpha)
    {
        var cluster = Find(id);
        if (cluster.Locked) throw new InvalidOperationException("Taste cluster is locked.");
        if (!double.IsFinite(alpha) || alpha is <= 0 or > 1)
            throw new ArgumentException("Invalid EMA alpha.", nameof(alpha));
        if (mean.Length != 512 || mean.Any(x => !float.IsFinite(x)) || mean.All(x => x == 0))
            throw new ArgumentException("Invalid mean embedding.", nameof(mean));
        cluster.Update(cluster.Blend(mean, alpha), cluster.Weight);
        Version++;
    }

    public void Remove(Guid id)
    {
        var cluster = Find(id);
        if (_clusters.Count == 1) throw new InvalidOperationException("A taste profile requires at least one cluster.");
        _clusters.Remove(cluster);
        NormalizeWeights(_clusters.Any(c => !c.Locked));
        Version++;
    }

    public static string UniqueLabel(string label, IEnumerable<string> existing)
    {
        var used = existing.ToHashSet(StringComparer.OrdinalIgnoreCase);
        label = label.Trim();
        if (label.Length == 0) label = "Khám phá";
        var root = label[..Math.Min(label.Length, 40)];
        var candidate = root;
        for (var number = 2; used.Contains(candidate); number++)
        {
            var suffix = " " + number;
            candidate = root[..Math.Min(root.Length, 40 - suffix.Length)] + suffix;
        }
        return candidate;
    }

    // Creation/update already advances Version; lazy backfill is a separate mutation.
    public void NameMissingClusters(IReadOnlyDictionary<Guid, string> names, bool partOfMutation)
    {
        var changed = false;
        foreach (var cluster in _clusters.Where(c => string.IsNullOrWhiteSpace(c.Label)))
        {
            if (!names.TryGetValue(cluster.Id, out var name)) continue;
            cluster.Rename(UniqueLabel(name, _clusters.Select(c => c.Label)));
            changed = true;
        }
        if (changed && !partOfMutation) Version++;
    }

    public void Rename(Guid id, string label)
    {
        TasteCluster.ValidateLabel(label);
        var cluster = Find(id);
        if (cluster.Label == label) return;
        cluster.Rename(label);
        Version++;
    }

    public void PatchCluster(Guid id, string? label, bool? locked)
    {
        if (label is not null) TasteCluster.ValidateLabel(label);
        var cluster = Find(id);
        var rename = label is not null && label != cluster.Label;
        var toggle = locked.HasValue && locked.Value != cluster.Locked;
        if (!rename && !toggle) return;
        if (rename) cluster.Rename(label!);
        if (toggle) cluster.SetLocked(locked!.Value);
        Version++;
    }

    public void SetLocked(Guid id, bool locked)
    {
        var cluster = Find(id);
        if (cluster.Locked == locked) return;
        cluster.SetLocked(locked);
        Version++;
    }

    private TasteCluster Find(Guid id) => _clusters.SingleOrDefault(c => c.Id == id)
        ?? throw new KeyNotFoundException("Taste cluster not found.");

    private void MergeClosestUnlocked()
    {
        var candidates = _clusters.Where(c => !c.Locked).ToArray();
        var pair = (from a in Enumerable.Range(0, candidates.Length)
                    from b in Enumerable.Range(a + 1, candidates.Length - a - 1)
                    select (A: candidates[a], B: candidates[b]))
            .MaxBy(p => p.A.Similarity(p.B.Centroid));
        var weight = pair.A.Weight + pair.B.Weight;
        pair.A.Update(pair.A.Blend(pair.B.Centroid, weight == 0 ? 0.5 : pair.B.Weight / weight), weight);
        _clusters.Remove(pair.B);
    }

    private void NormalizeWeights(bool preserveLocked)
    {
        var adjustable = _clusters.Where(c => !preserveLocked || !c.Locked).ToArray();
        var reserved = preserveLocked ? _clusters.Where(c => c.Locked).Sum(c => c.Weight) : 0;
        var total = adjustable.Sum(c => c.Weight);
        var available = Math.Clamp(1 - reserved, 0, 1);
        foreach (var cluster in adjustable)
            cluster.SetWeight((total == 0 ? 1d / adjustable.Length : cluster.Weight / total) * available);
    }
}
