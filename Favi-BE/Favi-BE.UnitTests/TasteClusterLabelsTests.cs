using Favi_BE.API.Application.ContentDiscovery;
using Favi_BE.Modules.ContentDiscovery.Application.Contracts;
using Favi_BE.Modules.ContentDiscovery.Application.Feed;
using Favi_BE.Modules.ContentDiscovery.Domain.Taste;

namespace Favi_BE.UnitTests;

public sealed class TasteClusterLabelsTests
{
    private static float[] Axis(int i) { var v = new float[512]; v[i] = 1; return v; }

    [Fact]
    public void FromTags_PicksMostFrequentTag_MapsToVietnamese_AndCapitalizesUnknown()
    {
        Assert.Equal("Du lịch & thiên nhiên", TasteClusterLabels.FromTags(["#travel", "Travel", "food"]));
        Assert.Equal("Ẩm thực", TasteClusterLabels.FromTags(["food", "food", "travel"]));
        Assert.Equal("Sunset", TasteClusterLabels.FromTags(["sunset", "#sunset", "x"]));
        Assert.Equal("Khám phá", TasteClusterLabels.FromTags([]));
        Assert.Equal("Khám phá", TasteClusterLabels.FromTags([" ", "#"]));
    }

    [Fact]
    public void UniqueLabel_AppendsNumberAndRespectsMaxLength()
    {
        Assert.Equal("Ẩm thực", TasteProfile.UniqueLabel("Ẩm thực", ["Thời trang"]));
        Assert.Equal("Ẩm thực 2", TasteProfile.UniqueLabel("Ẩm thực", ["ẩm thực"]));
        Assert.Equal("Ẩm thực 3", TasteProfile.UniqueLabel("Ẩm thực", ["Ẩm thực", "Ẩm thực 2"]));
        var longName = new string('a', 60);
        var unique = TasteProfile.UniqueLabel(longName, [new string('a', 40)]);
        Assert.True(unique.Length <= 40);
        Assert.EndsWith(" 2", unique);
    }

    [Fact]
    public void NameMissingClusters_FillsEmptyOnly_AvoidsDuplicates_AndBumpsVersionOnlyWhenStandalone()
    {
        var profile = TasteProfile.CreateWithCluster(Guid.NewGuid(), "image", Axis(0), "");
        profile.AddCluster("image", Axis(1), "");
        var names = profile.Clusters.ToDictionary(c => c.Id, _ => "Ẩm thực");
        var version = profile.Version;
        profile.NameMissingClusters(names, partOfMutation: false);
        Assert.Equal(version + 1, profile.Version);
        Assert.Equal(["Ẩm thực", "Ẩm thực 2"], profile.Clusters.Select(c => c.Label).OrderBy(x => x));
        profile.NameMissingClusters(names, partOfMutation: false);
        Assert.Equal(version + 1, profile.Version);
    }

    [Fact]
    public void ReasonBuilder_EmptyLabel_FallsBackWithoutQuotes()
    {
        var cluster = TasteProfile.CreateWithCluster(Guid.NewGuid(), "image", Axis(0), "").Clusters.Single();
        var candidate = new FeedCandidate(Guid.NewGuid(), DateTime.UtcNow, Axis(0));
        var reason = new ReasonBuilder().Build(new ScoredCandidate(candidate, 1, cluster));
        Assert.Equal("taste", reason.Code);
        Assert.Equal("Giống gu của bạn", reason.Text);
    }

    [Fact]
    public void TasteProfileView_DoesNotExposeCentroid()
    {
        var profile = TasteProfile.CreateWithCluster(Guid.NewGuid(), "image", Axis(0), "Ẩm thực");
        var view = TasteProfileView.From(profile);
        Assert.Equal("Ẩm thực", Assert.Single(view.Clusters).Label);
        Assert.DoesNotContain(typeof(TasteClusterView).GetProperties(), p => p.Name == "Centroid");
    }
}
