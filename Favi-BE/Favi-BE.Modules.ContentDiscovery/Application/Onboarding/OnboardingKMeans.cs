namespace Favi_BE.Modules.ContentDiscovery.Application.Onboarding;

public static class OnboardingKMeans
{
    public static float[][] Fit(IReadOnlyList<float[]> samples)
    {
        if (samples.Count < 8) throw new ArgumentException("At least eight vectors are required.");
        var vectors = samples.Select(Normalize).ToArray();
        var random = new Random(12);
        var centers = new List<float[]> { vectors[random.Next(vectors.Length)] };
        while (centers.Count < 8)
        {
            var distances = vectors.Select(v => centers.Min(c => Distance(v, c))).ToArray();
            var total = distances.Sum();
            if (total <= 1e-12) throw new ArgumentException("At least eight distinct directions are required.");
            var target = random.NextDouble() * total;
            var index = 0;
            while (index < distances.Length - 1 && (target -= distances[index]) > 0) index++;
            centers.Add(vectors[index]);
        }
        var assignments = Enumerable.Repeat(-1, vectors.Length).ToArray();
        for (var iteration = 0; iteration < 30; iteration++)
        {
            var changed = false;
            for (var i = 0; i < vectors.Length; i++)
            {
                var nearest = Enumerable.Range(0, 8).MinBy(j => Distance(vectors[i], centers[j]));
                changed |= assignments[i] != nearest;
                assignments[i] = nearest;
            }
            if (!changed) break;
            for (var j = 0; j < 8; j++)
            {
                var members = Enumerable.Range(0, vectors.Length).Where(i => assignments[i] == j).ToArray();
                if (members.Length == 0) continue;
                var mean = Enumerable.Range(0, 512)
                    .Select(d => (float)members.Average(i => (double)vectors[i][d])).ToArray();
                // Opposite directions have no mean direction; retain the previous center.
                if (mean.Any(x => x != 0)) centers[j] = Normalize(mean);
            }
        }
        return centers.ToArray();
    }

    public static float[] Normalize(float[] vector)
    {
        if (vector.Length != 512 || vector.Any(x => !float.IsFinite(x)))
            throw new ArgumentException("Expected a finite 512-dimensional vector.");
        var norm = Math.Sqrt(vector.Sum(x => (double)x * x));
        if (norm == 0) throw new ArgumentException("Zero vector is invalid.");
        return vector.Select(x => (float)(x / norm)).ToArray();
    }

    public static double Distance(float[] a, float[] b)
    {
        double sum = 0;
        for (var i = 0; i < a.Length; i++)
        {
            var delta = (double)a[i] - b[i];
            sum += delta * delta;
        }
        return sum;
    }
}
