using Favi_BE.API.Application.ContentDiscovery;
using Favi_BE.Data;
using Favi_BE.Models.Entities;
using Favi_BE.Models.Entities.JoinTables;
using Favi_BE.Models.Enums;
using Microsoft.EntityFrameworkCore;

namespace Favi_BE.UnitTests;

public class TasteCandidateFilterTests
{
    [Fact]
    public async Task FiltersUnsafeOwnLikedPrivateAndDuplicatePostsButKeepsFollowedPosts()
    {
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var viewer = new Profile { Id = Guid.NewGuid(), Username = "viewer" };
        var author = new Profile { Id = Guid.NewGuid(), Username = "author" };
        var banned = new Profile { Id = Guid.NewGuid(), Username = "banned", IsBanned = true };
        db.Profiles.AddRange(viewer, author, banned);
        Post Post(Profile owner) => new() { Id = Guid.NewGuid(), ProfileId = owner.Id, Profile = owner,
            CreatedAt = DateTime.UtcNow, Privacy = PrivacyLevel.Public };
        var visible = Post(author); var followed = Post(author); followed.Privacy = PrivacyLevel.Followers;
        var own = Post(viewer); var archived = Post(author); archived.IsArchived = true;
        var deleted = Post(author); deleted.DeletedDayExpiredAt = DateTime.UtcNow;
        var nsfw = Post(author); nsfw.IsNSFW = true;
        var hidden = Post(author); hidden.Privacy = PrivacyLevel.Private;
        var liked = Post(author); var blocked = Post(banned);
        var posts = new[] { visible, followed, own, archived, deleted, nsfw, hidden, liked, blocked };
        db.Posts.AddRange(posts);
        db.Follows.Add(new Follow { FollowerId = viewer.Id, FolloweeId = author.Id });
        db.Reactions.Add(new Reaction { Id = Guid.NewGuid(), ProfileId = viewer.Id, PostId = liked.Id, Type = ReactionType.Like });
        await db.SaveChangesAsync();
        var filter = new CandidateFilter(db);
        var result = await filter.ApplyAsync(viewer.Id, posts.Select(p => p.Id).Append(visible.Id), default);
        Assert.Equal(new[] { visible.Id, followed.Id }.Order(), result.Select(p => p.Id).Order());
        Assert.Equal(2, (await new SocialCandidateSource(db, filter).GetAsync(viewer.Id, 100, default)).Count);
        viewer.IsBanned = true; await db.SaveChangesAsync();
        Assert.Empty(await filter.ApplyAsync(viewer.Id, posts.Select(p => p.Id), default));
    }
}
