using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Favi_BE.Evaluation;
using Favi_BE.Modules.ContentDiscovery.Application.ColdStart;
using Favi_BE.Modules.ContentDiscovery.Application.Feed;
using Favi_BE.Modules.ContentDiscovery.Application.Onboarding;
using Favi_BE.Modules.ContentDiscovery.Domain.Taste;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
var root = Path.GetFullPath(args.Length > 0 ? args[0] : "evaluation");
var raw = File.ReadAllBytes(Path.Combine(root, "data/snapshot.json"));
using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "data/manifest.json")));
if (!Convert.ToHexString(SHA256.HashData(raw)).Equals(manifest.RootElement.GetProperty("sha256").GetString(), StringComparison.OrdinalIgnoreCase))
    throw new InvalidDataException("Snapshot checksum mismatch");
var snapshot = JsonSerializer.Deserialize<Snapshot>(raw, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
var simulator = new Simulator(snapshot);
Directory.CreateDirectory(Path.Combine(root, "results"));
var configurations = new List<Configuration> {
    new("random", "main_results"), new("popularity", "main_results"), new("cold_start", "main_results"),
    new("cold_start_oracle", "main_results"), new("full", "main_results"), new("one_centroid", "ablation"), new("no_mmr", "ablation", Lambda: 1),
    new("no_exploration_slots", "ablation", ExplorationSlots: 0)
};
foreach (var alpha in new[] { .1, .2, .3 })
foreach (var tau in new[] { .45, .55, .65 }) configurations.Add(new("full", "sweep_alpha_tau", alpha, tau));
foreach (var lambda in new[] { .5, .7, .9 }) configurations.Add(new("full", "sweep_lambda", Lambda: lambda));
// Seed scenarios and like variates are shared by all methods; mutable state never is.
var scenarios = new[] { 30, 31, 32 }.ToDictionary(seed => seed, simulator.Scenarios);
var results = new System.Collections.Concurrent.ConcurrentBag<Result>();
Parallel.ForEach(configurations, new ParallelOptions { MaxDegreeOfParallelism = 4 }, config => {
    foreach (var seed in new[] { 30, 31, 32 }) {
        results.Add(simulator.Run(config, seed, scenarios[seed]));
        Console.WriteLine($"Completed {config.Family}/{config.Method} alpha={config.Alpha} tau={config.Tau} lambda={config.Lambda} seed={seed}");
    }
});
foreach (var seed in new[] { 30, 31, 32 }) {
    var duplicates = results.Where(r => r.Seed == seed && r.Config.Method == "full" &&
        r.Config.Alpha == .2 && r.Config.Tau == .55 && r.Config.Lambda == .7).ToArray();
    if (duplicates.Length != 3 || duplicates.Any(r => !r.Values.SequenceEqual(duplicates[0].Values)))
        throw new InvalidDataException("Paired duplicate configurations must reproduce identical metrics");
}
foreach (var family in configurations.Select(c => c.Family).Distinct()) {
    var rows = results.Where(r => r.Config.Family == family).OrderBy(r => r.Config.Method)
        .ThenBy(r => r.Config.Alpha).ThenBy(r => r.Config.Tau).ThenBy(r => r.Config.Lambda).ToList();
    var lines = new List<string> { "method,alpha,tau,lambda,precision_mean,precision_std,ndcg_mean,ndcg_std,category_coverage_mean,category_coverage_std,cluster_coverage_mean,cluster_coverage_std,fresh48h_mean,fresh48h_std,low_exposure_mean,low_exposure_std,fresh_pool_share_mean,fresh_pool_share_std,onboarding_shortage_users_mean,onboarding_shortage_users_std" };
    foreach (var group in rows.GroupBy(r => r.Config)) {
        var c = group.Key;
        lines.Add(string.Join(",", new[] { c.Method, F(c.Alpha), F(c.Tau), F(c.Lambda) }
            .Concat(Enumerable.Range(0, 8).SelectMany(i => Stats(group.OrderBy(r => r.Seed).Select(r => r.Values[i]))))));
    }
    File.WriteAllLines(Path.Combine(root, "results", family + ".csv"), lines);
}
var seedLines = new List<string> { "family,method,alpha,tau,lambda,seed,precision,ndcg,category_coverage,cluster_coverage,fresh48h,low_exposure,fresh_pool_share,onboarding_shortage_users" };
seedLines.AddRange(results.OrderBy(r => r.Config.Family).ThenBy(r => r.Config.Method).ThenBy(r => r.Config.Alpha)
    .ThenBy(r => r.Config.Tau).ThenBy(r => r.Config.Lambda).ThenBy(r => r.Seed)
    .Select(r => string.Join(",", new[] { r.Config.Family, r.Config.Method, F(r.Config.Alpha), F(r.Config.Tau), F(r.Config.Lambda), r.Seed.ToString() }.Concat(r.Values.Select(F)))));
File.WriteAllLines(Path.Combine(root, "results/seed_results.csv"), seedLines);
var editLines = new List<string> { "seed,delete_users,delete_na_users,delete_reduction_percent,delete_target_met,locked_centroid_drift,locked_weight_drift,locked_share_before,locked_share_after" };
foreach (var seed in new[] { 30, 31, 32 }) editLines.Add(simulator.Edits(seed, scenarios[seed]));
File.WriteAllLines(Path.Combine(root, "results/edit_compliance.csv"), editLines);
static string F(double x) => double.IsFinite(x) ? x.ToString("G17", CultureInfo.InvariantCulture) : throw new InvalidDataException("Non-finite metric");
static string[] Stats(IEnumerable<double> source) {
    var values = source.ToArray(); var mean = values.Average();
    return [F(mean), F(Math.Sqrt(values.Sum(x => (x - mean) * (x - mean)) / (values.Length - 1)))];
}

record Post(Guid Id, Guid Author, DateTime CreatedAt, string Category, float[] Vector, string[] Images,
    string[] Tags, int Reactions, int Comments, int Likes, int AuthorPrivacy);
record GridImage(Guid PostId, string MediaUrl, float[] Vector);
record Grid(float[][] Centroids, GridImage[] Images);
record Snapshot(DateTime Now, Post[] Posts, Grid Grid);
record Configuration(string Method, string Family, double Alpha = .2, double Tau = .55, double Lambda = .7, int ExplorationSlots = 2);
record Scenario(int User, Dictionary<string, double> Truth, GridImage[] Selected, bool Shortage);
record Result(Configuration Config, int Seed, double[] Values);

sealed class Simulator {
    readonly Snapshot snapshot;
    readonly Post[] posts;
    readonly Dictionary<Guid, Post> map;
    readonly string[] categories;
    readonly FeedScorer scorer = new();
    readonly MmrReranker reranker = new();
    readonly ReasonBuilder reasons = new();
    public Simulator(Snapshot snapshot) {
        this.snapshot = snapshot;
        map = snapshot.Posts.ToDictionary(p => p.Id);
        var gridUrls = snapshot.Grid.Images.SelectMany(i => map[i.PostId].Images).ToHashSet();
        var gridIds = snapshot.Grid.Images.Select(i => i.PostId).ToHashSet();
        posts = snapshot.Posts.Where(p => !gridIds.Contains(p.Id) && !p.Images.Any(gridUrls.Contains)).OrderBy(p => p.Id).ToArray();
        if (posts.Length < 100 || snapshot.Grid.Images.Select(i => i.PostId).Distinct().Count() != 24)
            throw new InvalidDataException("Invalid evaluation/grid split");
        categories = posts.Select(p => p.Category).Distinct().Order().ToArray();
        foreach (var p in snapshot.Posts) _ = OnboardingKMeans.Normalize(p.Vector);
        foreach (var c in snapshot.Grid.Centroids) _ = OnboardingKMeans.Normalize(c);
        // Exercise the production deterministic k-means on the frozen sample, retaining the actual cached grid for onboarding.
        var fitted = OnboardingKMeans.Fit(snapshot.Posts.Take(3000).Select(p => p.Vector).ToArray());
        if (fitted.Length != 8) throw new InvalidDataException("Invalid k-means result");
        Console.WriteLine($"Evaluation catalog={posts.Length}, categories={categories.Length}, grid=24, clock={snapshot.Now:O}");
    }
    public Scenario[] Scenarios(int seed) {
        var random = new Random(seed); var result = new List<Scenario>();
        for (var user = 0; user < 200; user++) {
            var remaining = categories.ToList(); var truth = new Dictionary<string, double>();
            var count = random.Next(1, 4);
            for (var i = 0; i < count; i++) {
                var category = Sample(remaining, c => 1d / (Array.IndexOf(categories, c) + 1), random);
                remaining.Remove(category); truth[category] = 1d / (i + 1);
            }
            var total = truth.Values.Sum(); foreach (var c in truth.Keys.ToArray()) truth[c] /= total;
            var pool = snapshot.Grid.Images.ToList(); var selected = new List<GridImage>();
            var shortage = pool.Count(i => truth.ContainsKey(map[i.PostId].Category)) < 6;
            for (var i = 0; i < 6; i++) {
                var image = Sample(pool, x => truth.GetValueOrDefault(map[x.PostId].Category, .02), random);
                selected.Add(image); pool.Remove(image);
            }
            // Production submission follows grid order, rather than click order.
            result.Add(new(user, truth, snapshot.Grid.Images.Where(i => selected.Contains(i)).ToArray(), shortage));
        }
        return result.ToArray();
    }
    static T Sample<T>(IReadOnlyList<T> pool, Func<T, double> weight, Random random) {
        var target = random.NextDouble() * pool.Sum(weight);
        foreach (var item in pool) if ((target -= weight(item)) <= 0) return item;
        return pool[^1];
    }
    TasteProfile Profile(Scenario scenario, bool single = false) => single
        ? TasteProfile.CreateWithCluster(UserId(scenario.User), "onboarding", Mean(scenario.Selected.Select(i => i.Vector).ToArray()), "")
        : TasteProfile.CreateFromOnboarding(UserId(scenario.User), scenario.Selected.Select(i => i.Vector).ToArray(), snapshot.Grid.Centroids);
    static Guid UserId(int user) => new(user + 1, 0, 0, new byte[8]);
    static float[] Mean(float[][] vectors) => OnboardingKMeans.Normalize(Enumerable.Range(0, 512).Select(i => (float)vectors.Average(v => (double)v[i])).ToArray());
    // Counter-based paired variates: no method-dependent consumption of an RNG stream.
    static double Uniform(int seed, int user, int session, Guid id) {
        Span<byte> input = stackalloc byte[28]; id.TryWriteBytes(input);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(input[16..], seed);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(input[20..], user);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(input[24..], session);
        return System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(SHA256.HashData(input)) / 4294967296d;
    }
    public Result Run(Configuration config, int seed, Scenario[] scenarios) {
        var sums = new double[8];
        sums[6] = posts.Count(p => p.CreatedAt > snapshot.Now.AddHours(-48)) / (double)posts.Length;
        // Impressions are global across these 200 new users, isolated per method/configuration/seed.
        var impressions = new Dictionary<Guid, long>(); long total = 0;
        foreach (var s in scenarios) {
            var profile = Profile(s, config.Method == "one_centroid"); var liked = new HashSet<Guid>();
            if (s.Shortage) sums[7]++;
            for (var session = 0; session < 5; session++) {
                var eligible = config.Method is "cold_start" or "cold_start_oracle" ? posts.Where(p => p.AuthorPrivacy == 0).ToArray()
                    : posts.Where(p => !liked.Contains(p.Id)).ToArray();
                var page = Select(config, profile, eligible, impressions, total, s, seed, session);
                var relevant = page.Select(p => s.Truth.ContainsKey(p.Category)).ToArray();
                sums[0] += EvaluationMetrics.PrecisionAt20(relevant);
                sums[1] += EvaluationMetrics.NdcgAt20(relevant, eligible.Count(p => s.Truth.ContainsKey(p.Category)));
                sums[2] += page.Select(p => p.Category).Distinct().Count() / (double)categories.Length;
                var clusters = profile.Clusters.ToArray();
                sums[3] += page.Select(p => Nearest(p, clusters).Id).Distinct().Count() / (double)clusters.Length;
                sums[4] += EvaluationMetrics.Fresh48hAt20(page.Select(p => p.CreatedAt), snapshot.Now);
                sums[5] += EvaluationMetrics.LowExposureAt20(page.Select(p => impressions.GetValueOrDefault(p.Id)));
                foreach (var p in page) {
                    impressions[p.Id] = impressions.GetValueOrDefault(p.Id) + 1; total++;
                    if (Uniform(seed, s.User, session, p.Id) >= (s.Truth.ContainsKey(p.Category) ? .6 : .05)) continue;
                    liked.Add(p.Id);
                    if (config.Method is "random" or "popularity" or "cold_start" or "cold_start_oracle") continue;
                    // tau=-1 forces the real EMA branch to keep the ablation at one centroid throughout.
                    profile.ApplyLike(p.Vector, config.Alpha, config.Method == "one_centroid" ? -1 : config.Tau);
                }
            }
        }
        for (var i = 0; i < 6; i++) sums[i] /= 1000;
        return new(config, seed, sums);
    }
    bool IsNew(Post p, Dictionary<Guid, long> impressions) => p.CreatedAt > snapshot.Now.AddHours(-48) || impressions.GetValueOrDefault(p.Id) < 50;
    static TasteCluster Nearest(Post p, TasteCluster[] clusters) => clusters.MaxBy(c => FeedScorer.Cosine(p.Vector, c.Centroid))!;
    List<Post> Select(Configuration c, TasteProfile profile, Post[] eligible, Dictionary<Guid, long> impressions,
        long total, Scenario s, int seed, int session) {
        if (c.Method == "random") return eligible.OrderBy(p => Uniform(seed, s.User, session + 100, p.Id)).Take(20).ToList();
        if (c.Method == "popularity") return eligible.OrderByDescending(p => p.Reactions + 2 * p.Comments).ThenByDescending(p => p.CreatedAt).ThenBy(p => p.Id).Take(20).ToList();
        if (c.Method is "cold_start" or "cold_start_oracle") {
            // Static topic baseline deliberately ignores likes, matching the approved non-adaptive protocol.
            var topics = c.Method == "cold_start_oracle"
                ? s.Truth.Keys.SelectMany(category => snapshot.Posts.First(p => p.Category == category).Tags).Distinct().ToArray()
                : EvaluationMetrics.OnboardingTopics(s.Selected.Select(i => map[i.PostId].Tags));
            var ordered = posts.Where(p => p.AuthorPrivacy == 0).OrderByDescending(p => p.Reactions + 2 * p.Comments).ThenByDescending(p => p.CreatedAt).ThenBy(p => p.Id).ToArray();
            var pool = topics.SelectMany(t => ordered.Where(p => p.Tags.Contains(t)).Take(20)
                .Select((p, i) => new ColdStartCandidate(p.Id, p.Author, -i, p.Tags)))
                .Concat(ordered.Take(60).Select((p, i) => new ColdStartCandidate(p.Id, p.Author, -100 - i, p.Tags)));
            return ColdStartRanker.Rank(pool, topics).Take(20).Select(id => map[id]).ToList();
        }
        return Rank(c, profile, eligible, impressions, total).Select(x => map[x.Candidate.Id]).ToList();
    }
    List<ScoredCandidate> Rank(Configuration c, TasteProfile profile, Post[] eligible, Dictionary<Guid, long> impressions, long total) {
        var options = new TasteFeedOptions { Lambda = c.Lambda, ExplorationSlots = c.ExplorationSlots };
        var clusters = profile.Clusters.ToList();
        var quotas = clusters.Select(x => (int)Math.Floor(x.Weight * options.TasteCandidates)).ToArray();
        foreach (var i in Enumerable.Range(0, clusters.Count).OrderByDescending(i => clusters[i].Weight * options.TasteCandidates - quotas[i]).Take(options.TasteCandidates - quotas.Sum())) quotas[i]++;
        // Retrieval precedes the user's liked filter, as in TasteCandidateSource + CandidateFilter.
        var taste = clusters.SelectMany((cluster, i) => {
            var centroid = cluster.Centroid;
            return posts.OrderByDescending(p => FeedScorer.Cosine(p.Vector, centroid)).ThenBy(p => p.Id).Take(quotas[i]);
        }).Select(p => p.Id).ToHashSet();
        var explore = eligible.Where(p => IsNew(p, impressions)).OrderByDescending(p => p.CreatedAt).ThenBy(p => p.Id)
            .Take(options.ExplorationCandidates).Select(p => p.Id).ToHashSet();
        var candidates = eligible.Where(p => taste.Contains(p.Id) || explore.Contains(p.Id))
            .Select(p => new FeedCandidate(p.Id, p.CreatedAt, p.Vector, Exploration: explore.Contains(p.Id), Impressions: impressions.GetValueOrDefault(p.Id)));
        var scored = scorer.Score(candidates, clusters, total, snapshot.Now, options);
        var ranked = reranker.Rank(scored, options.Lambda, 20, options.ExplorationSlots, options.MinSlotsPerCluster, maxPages: 1).ToList();
        foreach (var item in ranked) _ = reasons.Build(item);
        if (ranked.Select(p => p.Candidate.Id).Distinct().Count() != ranked.Count) throw new InvalidDataException("Duplicate page IDs");
        return ranked;
    }
    public string Edits(int seed, Scenario[] scenarios) {
        var reductions = new List<double>(); var beforeShares = new List<double>(); var afterShares = new List<double>();
        double maxCentroid = 0, maxWeight = 0; var na = 0; var config = new Configuration("full", "edits");
        foreach (var s in scenarios) {
            var deletion = Profile(s); var clusters = deletion.Clusters.ToArray();
            if (clusters.Length > 1) {
                var target = clusters[0]; var membership = posts.Where(p => Nearest(p, clusters).Id == target.Id).Select(p => p.Id).ToHashSet();
                var before = Rank(config, deletion, posts, [], 0).Count(p => membership.Contains(p.Candidate.Id));
                deletion.Remove(target.Id);
                var after = Rank(config, deletion, posts, [], 0).Count(p => membership.Contains(p.Candidate.Id));
                if (before == 0) na++; else reductions.Add(100d * (before - after) / before);
            } else na++;
            var locked = Profile(s); var initial = locked.Clusters.ToArray(); var cluster = initial[0];
            var centroid = cluster.Centroid; var weight = cluster.Weight;
            var memberIds = posts.Where(p => Nearest(p, initial).Id == cluster.Id).Select(p => p.Id).ToHashSet();
            locked.SetLocked(cluster.Id, true);
            beforeShares.Add(Rank(config, locked, posts, [], 0).Count(p => memberIds.Contains(p.Candidate.Id)) / 20d);
            var liked = new HashSet<Guid>(); var counts = new Dictionary<Guid, long>(); long total = 0;
            for (var session = 0; session < 5; session++) {
                var page = Rank(config, locked, posts.Where(p => !liked.Contains(p.Id)).ToArray(), counts, total);
                foreach (var item in page) {
                    var p = map[item.Candidate.Id]; counts[p.Id] = counts.GetValueOrDefault(p.Id) + 1; total++;
                    if (Uniform(seed, s.User, session, p.Id) < (s.Truth.ContainsKey(p.Category) ? .6 : .05)) {
                        liked.Add(p.Id); locked.ApplyLike(p.Vector);
                    }
                }
            }
            // Fixed pool/counts isolate profile changes from impression and liked-item filtering.
            afterShares.Add(Rank(config, locked, posts, [], 0).Count(p => memberIds.Contains(p.Candidate.Id)) / 20d);
            var drift = centroid.SequenceEqual(cluster.Centroid) ? 0 : 1 - FeedScorer.Cosine(centroid, cluster.Centroid);
            maxCentroid = Math.Max(maxCentroid, drift); maxWeight = Math.Max(maxWeight, Math.Abs(weight - cluster.Weight));
        }
        if (maxCentroid != 0 || maxWeight != 0) throw new InvalidDataException("Locked cluster drift");
        var reduction = reductions.Count == 0 ? "N/A" : reductions.Average().ToString("G17", CultureInfo.InvariantCulture);
        return string.Join(",", seed, reductions.Count, na, reduction, reductions.Count > 0 && reductions.Average() >= 80, maxCentroid, maxWeight, beforeShares.Average(), afterShares.Average());
    }
}
