using Favi_BE.API.Application.ContentDiscovery;
using Favi_BE.API.Models.Entities;
using Favi_BE.Data;
using Favi_BE.Models.Entities;
using Favi_BE.Models.Entities.JoinTables;
using Favi_BE.Models.Enums;
using Favi_BE.Modules.ContentDiscovery.Application.Feed;
using Favi_BE.Modules.ContentDiscovery.Domain.Taste;
using Microsoft.EntityFrameworkCore;

namespace Favi_BE.UnitTests;

public sealed class FriendRecommendationTests
{
    [Fact]
    public void FeedScorerPreservesLegacyBinarySocialWhenSocialScoreIsNull()
    {
        var now = DateTime.UtcNow;
        var profile = TasteProfile.CreateWithCluster(Guid.NewGuid(), "keyword", Axis(0), "art");
        var options = new TasteFeedOptions { TasteWeight = 0, RecencyWeight = 0, SocialWeight = 0.2, UcbCoefficient = 0 };
        var scorer = new FeedScorer();

        var legacySocial = new FeedCandidate(Guid.NewGuid(), now, Axis(0), Social: true);
        var legacyNonSocial = new FeedCandidate(Guid.NewGuid(), now, Axis(0), Social: false);
        var continuous = new FeedCandidate(Guid.NewGuid(), now, Axis(0), Social: true, SocialScore: 0.5);
        var clampedHigh = new FeedCandidate(Guid.NewGuid(), now, Axis(0), Social: true, SocialScore: 2.5);
        var clampedLow = new FeedCandidate(Guid.NewGuid(), now, Axis(0), Social: true, SocialScore: -1.0);

        var scored = scorer.Score([legacySocial, legacyNonSocial, continuous, clampedHigh, clampedLow],
            profile.Clusters.ToList(), 0, now, options);

        Assert.Equal(0.2, scored.Single(s => s.Candidate.Id == legacySocial.Id).Score, 8);
        Assert.Equal(0.0, scored.Single(s => s.Candidate.Id == legacyNonSocial.Id).Score, 8);
        Assert.Equal(0.1, scored.Single(s => s.Candidate.Id == continuous.Id).Score, 8);
        Assert.Equal(0.2, scored.Single(s => s.Candidate.Id == clampedHigh.Id).Score, 8);
        Assert.Equal(0.0, scored.Single(s => s.Candidate.Id == clampedLow.Id).Score, 8);
    }

    [Fact]
    public async Task SocialCandidateSourceHandlesZeroFollowsWithoutError()
    {
        await using var db = CreateDb();
        var viewer = new Profile { Id = Guid.NewGuid(), Username = "lonely_viewer" };
        db.Profiles.Add(viewer);
        await db.SaveChangesAsync();

        var source = new SocialCandidateSource(db, new CandidateFilter(db));
        var scores = await source.GetWithScoresAsync(viewer.Id, new TasteFeedOptions(), default);

        Assert.Empty(scores);
    }

    [Fact]
    public async Task SocialCandidateSourceRanksMutualAndHighAffinityAboveOneWayFollow()
    {
        await using var db = CreateDb();
        var now = DateTime.UtcNow;
        var viewer = new Profile { Id = Guid.NewGuid(), Username = "viewer" };
        var oneWay = new Profile { Id = Guid.NewGuid(), Username = "oneway" };
        var mutualLow = new Profile { Id = Guid.NewGuid(), Username = "mutual_low" };
        var mutualHigh = new Profile { Id = Guid.NewGuid(), Username = "mutual_high" };
        db.Profiles.AddRange(viewer, oneWay, mutualLow, mutualHigh);

        db.Follows.AddRange(
            new Follow { FollowerId = viewer.Id, FolloweeId = oneWay.Id, CreatedAt = now },
            new Follow { FollowerId = viewer.Id, FolloweeId = mutualLow.Id, CreatedAt = now },
            new Follow { FollowerId = mutualLow.Id, FolloweeId = viewer.Id, CreatedAt = now },
            new Follow { FollowerId = viewer.Id, FolloweeId = mutualHigh.Id, CreatedAt = now },
            new Follow { FollowerId = mutualHigh.Id, FolloweeId = viewer.Id, CreatedAt = now }
        );

        var pOneWay = NewPost(oneWay, now);
        var pMutualLow = NewPost(mutualLow, now);
        var pMutualHigh = NewPost(mutualHigh, now);
        var pMutualOldTarget = NewPost(mutualHigh, now.AddDays(-5));
        db.Posts.AddRange(pOneWay, pMutualLow, pMutualHigh, pMutualOldTarget);

        // Viewer interacted with mutualHigh recently (comment + repost) and with mutualLow only 45 days ago (outside 30d window).
        db.Comments.Add(new Comment
        {
            Id = Guid.NewGuid(), PostId = pMutualOldTarget.Id, ProfileId = viewer.Id,
            Content = "Nice!", CreatedAt = now.AddDays(-1)
        });
        db.Reposts.Add(new Repost
        {
            Id = Guid.NewGuid(), OriginalPostId = pMutualOldTarget.Id, ProfileId = viewer.Id,
            CreatedAt = now.AddDays(-1), UpdatedAt = now.AddDays(-1)
        });
        var oldPost = NewPost(mutualLow, now.AddDays(-50));
        db.Posts.Add(oldPost);
        db.Comments.Add(new Comment
        {
            Id = Guid.NewGuid(), PostId = oldPost.Id, ProfileId = viewer.Id,
            Content = "Old", CreatedAt = now.AddDays(-45)
        });
        await db.SaveChangesAsync();

        var source = new SocialCandidateSource(db, new CandidateFilter(db));
        var scores = await source.GetWithScoresAsync(viewer.Id, new TasteFeedOptions(), default);

        Assert.True(scores.ContainsKey(pOneWay.Id));
        Assert.True(scores.ContainsKey(pMutualLow.Id));
        Assert.True(scores.ContainsKey(pMutualHigh.Id));
        Assert.True(scores[pMutualHigh.Id] > scores[pMutualLow.Id]);
        Assert.True(scores[pMutualLow.Id] > scores[pOneWay.Id]);
        Assert.Equal(0.5, scores[pOneWay.Id], 6);
        Assert.Equal(0.75, scores[pMutualLow.Id], 6);
    }

    [Fact]
    public async Task SocialCandidateSourceIncludesSecondHopFriendActivityAndEnforcesPrivacy()
    {
        await using var db = CreateDb();
        var now = DateTime.UtcNow;
        var viewer = new Profile { Id = Guid.NewGuid(), Username = "viewer" };
        var friend = new Profile { Id = Guid.NewGuid(), Username = "friend" };
        var stranger = new Profile { Id = Guid.NewGuid(), Username = "stranger" };
        var banned = new Profile { Id = Guid.NewGuid(), Username = "banned", IsBanned = true };
        db.Profiles.AddRange(viewer, friend, stranger, banned);

        // Mutual friendship between viewer and friend; viewer does NOT follow stranger or banned.
        db.Follows.AddRange(
            new Follow { FollowerId = viewer.Id, FolloweeId = friend.Id, CreatedAt = now },
            new Follow { FollowerId = friend.Id, FolloweeId = viewer.Id, CreatedAt = now }
        );

        var publicLiked = NewPost(stranger, now.AddHours(-2), PrivacyLevel.Public);
        var followersOnlyLiked = NewPost(stranger, now.AddHours(-2), PrivacyLevel.Followers);
        var nsfwLiked = NewPost(stranger, now.AddHours(-2), PrivacyLevel.Public); nsfwLiked.IsNSFW = true;
        var archivedLiked = NewPost(stranger, now.AddHours(-2), PrivacyLevel.Public); archivedLiked.IsArchived = true;
        var bannedLiked = NewPost(banned, now.AddHours(-2), PrivacyLevel.Public);
        var staleLiked = NewPost(stranger, now.AddDays(-10), PrivacyLevel.Public);
        var alreadyLikedByViewer = NewPost(stranger, now.AddHours(-2), PrivacyLevel.Public);

        db.Posts.AddRange(publicLiked, followersOnlyLiked, nsfwLiked, archivedLiked, bannedLiked, staleLiked, alreadyLikedByViewer);

        db.Reactions.AddRange(
            new Reaction { Id = Guid.NewGuid(), ProfileId = friend.Id, PostId = publicLiked.Id, Type = ReactionType.Like, CreatedAt = now.AddHours(-1) },
            new Reaction { Id = Guid.NewGuid(), ProfileId = friend.Id, PostId = followersOnlyLiked.Id, Type = ReactionType.Like, CreatedAt = now.AddHours(-1) },
            new Reaction { Id = Guid.NewGuid(), ProfileId = friend.Id, PostId = nsfwLiked.Id, Type = ReactionType.Like, CreatedAt = now.AddHours(-1) },
            new Reaction { Id = Guid.NewGuid(), ProfileId = friend.Id, PostId = archivedLiked.Id, Type = ReactionType.Like, CreatedAt = now.AddHours(-1) },
            new Reaction { Id = Guid.NewGuid(), ProfileId = friend.Id, PostId = bannedLiked.Id, Type = ReactionType.Like, CreatedAt = now.AddHours(-1) },
            new Reaction { Id = Guid.NewGuid(), ProfileId = friend.Id, PostId = staleLiked.Id, Type = ReactionType.Like, CreatedAt = now.AddDays(-5) },
            new Reaction { Id = Guid.NewGuid(), ProfileId = friend.Id, PostId = alreadyLikedByViewer.Id, Type = ReactionType.Like, CreatedAt = now.AddHours(-1) },
            new Reaction { Id = Guid.NewGuid(), ProfileId = viewer.Id, PostId = alreadyLikedByViewer.Id, Type = ReactionType.Like, CreatedAt = now }
        );
        await db.SaveChangesAsync();

        var source = new SocialCandidateSource(db, new CandidateFilter(db));
        var scores = await source.GetWithScoresAsync(viewer.Id, new TasteFeedOptions(), default);

        Assert.True(scores.ContainsKey(publicLiked.Id));
        Assert.False(scores.ContainsKey(followersOnlyLiked.Id));
        Assert.False(scores.ContainsKey(nsfwLiked.Id));
        Assert.False(scores.ContainsKey(archivedLiked.Id));
        Assert.False(scores.ContainsKey(bannedLiked.Id));
        Assert.False(scores.ContainsKey(staleLiked.Id));
        Assert.False(scores.ContainsKey(alreadyLikedByViewer.Id));
    }

    [Fact]
    public async Task SocialCandidateSourceFallsBackToLegacyBehaviorWhenFlagsDisabled()
    {
        await using var db = CreateDb();
        var now = DateTime.UtcNow;
        var viewer = new Profile { Id = Guid.NewGuid(), Username = "viewer" };
        var followee = new Profile { Id = Guid.NewGuid(), Username = "followee" };
        var stranger = new Profile { Id = Guid.NewGuid(), Username = "stranger" };
        db.Profiles.AddRange(viewer, followee, stranger);
        db.Follows.Add(new Follow { FollowerId = viewer.Id, FolloweeId = followee.Id, CreatedAt = now });

        var pFollowee = NewPost(followee, now);
        var pSecondHop = NewPost(stranger, now);
        db.Posts.AddRange(pFollowee, pSecondHop);
        db.Reactions.Add(new Reaction
        {
            Id = Guid.NewGuid(), ProfileId = followee.Id, PostId = pSecondHop.Id,
            Type = ReactionType.Like, CreatedAt = now
        });
        await db.SaveChangesAsync();

        var source = new SocialCandidateSource(db, new CandidateFilter(db));
        var options = new TasteFeedOptions { EnableFriendAffinity = false, EnableFriendActivityCandidates = false };
        var scores = await source.GetWithScoresAsync(viewer.Id, options, default);

        Assert.Single(scores);
        Assert.Equal(1.0, scores[pFollowee.Id], 6);
        Assert.False(scores.ContainsKey(pSecondHop.Id));
    }

    [Fact]
    public async Task PostgresGraphCandidateSourceRanksMutualAboveOneWayAndSecondHop()
    {
        await using var db = CreateDb();
        var now = DateTime.UtcNow;
        var viewer = new Profile { Id = Guid.NewGuid(), Username = "viewer" };
        var mutual = new Profile { Id = Guid.NewGuid(), Username = "mutual" };
        var oneWay = new Profile { Id = Guid.NewGuid(), Username = "oneway" };
        var stranger = new Profile { Id = Guid.NewGuid(), Username = "stranger" };
        db.Profiles.AddRange(viewer, mutual, oneWay, stranger);

        db.Follows.AddRange(
            new Follow { FollowerId = viewer.Id, FolloweeId = mutual.Id, CreatedAt = now },
            new Follow { FollowerId = mutual.Id, FolloweeId = viewer.Id, CreatedAt = now },
            new Follow { FollowerId = viewer.Id, FolloweeId = oneWay.Id, CreatedAt = now }
        );

        var pMutual = NewPost(mutual, now);
        var pOneWay = NewPost(oneWay, now);
        var pSecondHop = NewPost(stranger, now);
        var pPrivate = NewPost(stranger, now, PrivacyLevel.Followers);
        db.Posts.AddRange(pMutual, pOneWay, pSecondHop, pPrivate);
        db.Reactions.AddRange(
            new Reaction { Id = Guid.NewGuid(), ProfileId = mutual.Id, PostId = pSecondHop.Id, Type = ReactionType.Like, CreatedAt = now },
            new Reaction { Id = Guid.NewGuid(), ProfileId = mutual.Id, PostId = pPrivate.Id, Type = ReactionType.Like, CreatedAt = now }
        );
        await db.SaveChangesAsync();

        var graph = new PostgresGraphCandidateSource(db);
        var results = await graph.GetAsync(viewer.Id, [], 50, default);

        Assert.Equal(3, results.Count);
        Assert.Equal(pMutual.Id, results[0].PostId);
        Assert.Equal(pOneWay.Id, results[1].PostId);
        Assert.Equal(pSecondHop.Id, results[2].PostId);
        Assert.DoesNotContain(results, r => r.PostId == pPrivate.Id);
    }

    private static AppDbContext CreateDb() =>
        new(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

    private static Post NewPost(Profile author, DateTime createdAt, PrivacyLevel privacy = PrivacyLevel.Public) =>
        new()
        {
            Id = Guid.NewGuid(),
            ProfileId = author.Id,
            Profile = author,
            Privacy = privacy,
            CreatedAt = createdAt,
            UpdatedAt = createdAt
        };

    private static float[] Axis(int axis)
    {
        var v = new float[512];
        v[axis] = 1f;
        return v;
    }
}
