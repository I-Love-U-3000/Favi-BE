namespace Favi_BE.Modules.ContentDiscovery.Domain.Taste;

public sealed class TasteCluster
{
    private float[] _centroid = [];
    public Guid Id { get; private set; }
    public float[] Centroid => (float[])_centroid.Clone();
    public double Weight { get; private set; }
    public bool Locked { get; private set; }
    public string Label { get; private set; } = "";
    public string Source { get; private set; } = "";
    public DateTime UpdatedAt { get; private set; }

    private TasteCluster() { }

    internal TasteCluster(string source, float[] centroid, string label, double weight)
    {
        if (source is not ("onboarding" or "like" or "image" or "keyword"))
            throw new ArgumentException("Unknown taste source.", nameof(source));
        ValidateLabel(label);
        Id = Guid.NewGuid();
        Source = source;
        _centroid = Normalize(centroid);
        Label = label;
        Weight = weight;
        UpdatedAt = DateTime.UtcNow;
    }

    internal static void ValidateLabel(string label)
    {
        ArgumentNullException.ThrowIfNull(label);
        if (label.Length > 40) throw new ArgumentException("Taste label must be at most 40 characters.", nameof(label));
    }

    internal static float[] Normalize(float[] vector)
    {
        ArgumentNullException.ThrowIfNull(vector);
        if (vector.Length != 512 || vector.Any(x => !float.IsFinite(x)))
            throw new ArgumentException("Embedding must contain 512 finite components.", nameof(vector));
        var norm = Math.Sqrt(vector.Sum(x => (double)x * x));
        if (norm == 0) throw new ArgumentException("Embedding must be nonzero.", nameof(vector));
        return vector.Select(x => (float)(x / norm)).ToArray();
    }

    internal double Similarity(float[] vector) => _centroid.Select((x, i) => (double)x * vector[i]).Sum();

    internal float[] Blend(float[] other, double fraction)
    {
        var vector = _centroid.Select((x, i) => (float)((1 - fraction) * x + fraction * other[i])).ToArray();
        // Antipodal vectors have no mean direction; retain the surviving direction.
        return vector.All(x => x == 0) ? Centroid : Normalize(vector);
    }

    internal void Update(float[] centroid, double weight)
    {
        _centroid = centroid;
        SetWeight(weight);
        UpdatedAt = DateTime.UtcNow;
    }

    internal void SetWeight(double weight)
    {
        if (Weight == weight) return;
        Weight = weight;
        UpdatedAt = DateTime.UtcNow;
    }

    internal void Rename(string label) { Label = label; UpdatedAt = DateTime.UtcNow; }
    internal void SetLocked(bool locked) { Locked = locked; UpdatedAt = DateTime.UtcNow; }
}
