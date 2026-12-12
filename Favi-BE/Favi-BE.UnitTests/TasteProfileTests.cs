using Favi_BE.Modules.ContentDiscovery.Domain.Taste;

namespace Favi_BE.UnitTests;

public class TasteProfileTests
{
    [Fact]
    public void ManualAddUsesOneOverClusterCountPlusOneBeforeNormalization()
    {
        var profile = Create(0, 0, 0, 1, 1, 1);
        profile.AddCluster("keyword", Axis(2), "neon city night");
        Assert.Equal(0.25, profile.Clusters.Last().Weight, 10);
        AssertValid(profile);
    }

    [Fact]
    public void ManualAddAndRemovePreserveLockedWeight()
    {
        var profile = Create(0, 0, 0, 1, 1, 2);
        var locked = profile.Clusters.First();
        profile.SetLocked(locked.Id, true);
        var before = Snapshot(locked);
        profile.AddCluster("keyword", Axis(3), "neon city night");
        Assert.Equal(before, Snapshot(locked));
        profile.Remove(profile.Clusters.First(c => c.Id != locked.Id).Id);
        Assert.Equal(before, Snapshot(locked));
        AssertValid(profile);
    }

    [Fact]
    public void RemoveWithOnlyLockedSurvivorsNormalizesAllWeights()
    {
        var profile = Create(0, 0, 0, 1, 1, 2);
        foreach (var cluster in profile.Clusters.Take(2)) profile.SetLocked(cluster.Id, true);
        profile.Remove(profile.Clusters.Last().Id);
        AssertValid(profile);
    }
    private static float[] Axis(int axis)
    {
        var vector = new float[512];
        vector[axis] = 1;
        return vector;
    }

    private static TasteProfile Create(params int[] axes) => TasteProfile.CreateFromOnboarding(
        Guid.NewGuid(), axes.Select(Axis).ToArray(), Enumerable.Range(0, 8).Select(Axis).ToArray());

    private static void AssertValid(TasteProfile profile)
    {
        Assert.InRange(profile.Clusters.Count, 1, 5);
        Assert.Equal(1, profile.Clusters.Sum(c => c.Weight), 10);
        Assert.All(profile.Clusters, c =>
        {
            Assert.InRange(c.Weight, 0, 1);
            Assert.Equal(1, Math.Sqrt(c.Centroid.Sum(x => (double)x * x)), 6);
        });
    }

    [Fact]
    public void Onboarding_GroupsByNearestCentroid_WeightsBySelectionCount()
    {
        var profile = Create(0, 0, 0, 0, 1, 1);
        Assert.Equal(2, profile.Clusters.Count);
        Assert.Equal(2d / 3, profile.Clusters.First().Weight, 10);
        Assert.Equal(1, profile.Version);
        Assert.All(profile.Clusters, c => Assert.Equal("onboarding", c.Source));
        AssertValid(profile);
    }

    [Fact]
    public void Onboarding_MergesMoreThanFiveGroups()
    {
        var profile = Create(0, 1, 2, 3, 4, 5, 6, 7);
        Assert.Equal(5, profile.Clusters.Count);
        AssertValid(profile);
    }

    [Fact]
    public void ApplyLike_UsesNormalizedEmaAndIncrementsVersion()
    {
        var profile = Create(0, 0, 0, 0, 1, 1);
        var cluster = profile.Clusters.First();
        var vector = Axis(0);
        vector[1] = 0.5f;
        profile.ApplyLike(vector);
        var norm = Math.Sqrt(1.25);
        var x = 0.8 + 0.2 / norm;
        var y = 0.1 / norm;
        Assert.Equal(x / Math.Sqrt(x * x + y * y), cluster.Centroid[0], 6);
        Assert.Equal(y / Math.Sqrt(x * x + y * y), cluster.Centroid[1], 6);
        Assert.True(cluster.Weight > 2d / 3);
        Assert.Equal(2, profile.Version);
        AssertValid(profile);
    }

    [Fact]
    public void LikeMatchingLockedCluster_IsCompleteNoOp()
    {
        var profile = Create(0, 0, 0, 0, 1, 1);
        var cluster = profile.Clusters.First();
        profile.SetLocked(cluster.Id, true);
        var before = Snapshot(profile);
        profile.ApplyLike(Axis(0));
        Assert.Equal(before, Snapshot(profile));
    }

    [Fact]
    public void EmaOfAnotherCluster_PreservesLockedWeightAndMetadata()
    {
        var profile = Create(0, 0, 0, 0, 1, 1);
        var locked = profile.Clusters.First();
        profile.SetLocked(locked.Id, true);
        var before = Snapshot(locked);
        var vector = Axis(1);
        vector[2] = 0.5f;
        profile.ApplyLike(vector);
        Assert.Equal(before, Snapshot(locked));
        AssertValid(profile);
    }

    [Fact]
    public void AutomaticMerge_PicksClosestUnlockedPair_AndPreservesLockedState()
    {
        var profile = Create(0, 0, 0, 0, 1, 1);
        var locked = profile.Clusters.First();
        var survivor = profile.Clusters.Last();
        var close = Axis(1);
        close[2] = 0.1f;
        profile.AddCluster("image", close, "close");
        var mergedId = profile.Clusters.Last().Id;
        profile.AddCluster("keyword", Axis(3), "third");
        profile.AddCluster("image", Axis(4), "fourth");
        profile.SetLocked(locked.Id, true);
        var before = Snapshot(locked);
        profile.ApplyLike(Axis(5));
        Assert.Equal(5, profile.Clusters.Count);
        Assert.Equal(before, Snapshot(locked));
        Assert.DoesNotContain(profile.Clusters, c => c.Id == mergedId);
        Assert.Contains(profile.Clusters, c => c.Id == survivor.Id);
        Assert.Equal("like", profile.Clusters.Last().Source);
        AssertValid(profile);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    public void FullProfile_WithoutUnlockedPair_CannotMerge(int lockedCount)
    {
        var profile = Create(0, 0, 1, 2, 3, 4);
        foreach (var cluster in profile.Clusters.Take(lockedCount)) profile.SetLocked(cluster.Id, true);
        var before = Snapshot(profile);
        profile.ApplyLike(Axis(6));
        Assert.Equal(before, Snapshot(profile));
        Assert.Throws<InvalidOperationException>(() => profile.AddCluster("image", Axis(6), "sixth"));
        Assert.Equal(before, Snapshot(profile));
    }

    [Fact]
    public void UserOperations_CanRenameUnlockAndRemoveLockedCluster_ButCannotRemoveLast()
    {
        var profile = Create(0, 0, 0, 0, 1, 1);
        var cluster = profile.Clusters.First();
        profile.SetLocked(cluster.Id, true);
        profile.Rename(cluster.Id, "Biển xanh");
        Assert.Equal("Biển xanh", cluster.Label);
        profile.SetLocked(cluster.Id, false);
        profile.SetLocked(cluster.Id, true);
        profile.Remove(cluster.Id);
        AssertValid(profile);
        Assert.Throws<InvalidOperationException>(() => profile.Remove(profile.Clusters.Single().Id));
    }

    [Fact]
    public void InvalidInputs_DoNotMutateAggregate_AndArraysAreDefensiveCopies()
    {
        var profile = Create(0, 0, 0, 0, 1, 1);
        var before = Snapshot(profile);
        Assert.Throws<ArgumentException>(() => profile.AddCluster("bad", Axis(0), ""));
        Assert.Throws<ArgumentException>(() => profile.AddCluster("image", new float[512], ""));
        Assert.Throws<ArgumentException>(() => profile.AddCluster("image", new float[511], ""));
        Assert.Throws<ArgumentException>(() => profile.Rename(profile.Clusters.First().Id, new string('x', 41)));
        Assert.Throws<ArgumentException>(() => profile.ApplyLike(Axis(0), double.NaN));
        var invalid = Axis(0);
        invalid[1] = float.PositiveInfinity;
        Assert.Throws<ArgumentException>(() => profile.ApplyLike(invalid));
        var centroid = profile.Clusters.First().Centroid;
        centroid[0] = 99;
        Assert.Equal(before, Snapshot(profile));
        Assert.Throws<ArgumentException>(() => Create(0, 1));
    }

    [Fact]
    public void RepeatedLikesAndManualAdditions_MaintainAllInvariants()
    {
        var profile = Create(0, 0, 0, 0, 1, 1);
        for (var i = 0; i < 100; i++)
        {
            profile.ApplyLike(Axis(i % 12));
            AssertValid(profile);
        }
        for (var i = 0; i < 20; i++)
        {
            profile.AddCluster("keyword", Axis(i), "test");
            AssertValid(profile);
        }
    }

    private static string Snapshot(TasteCluster cluster) => System.Text.Json.JsonSerializer.Serialize(cluster);
    private static string Snapshot(TasteProfile profile) => System.Text.Json.JsonSerializer.Serialize(profile);
}
