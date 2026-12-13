using System.Net;
using System.Net.Http.Json;
using Favi_BE.API.Application.ContentDiscovery;
using Favi_BE.API.DependencyInjection;
using Favi_BE.Controllers;
using Favi_BE.Data;
using Favi_BE.Models.Entities;
using Favi_BE.Models.Enums;
using Favi_BE.Modules.ContentDiscovery.Application.Contracts;
using Favi_BE.Modules.ContentDiscovery.Domain.Taste;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.Security.Claims;

namespace Favi_BE.UnitTests;

public sealed class TasteEditorTests
{
    private static float[] Axis(int i) { var v = new float[512]; v[i] = 1; return v; }

    [Fact]
    public void BlendCluster_ProtectsDomainInvariantsAndVersion()
    {
        var profile = TasteProfile.CreateWithCluster(Guid.NewGuid(), "image", Axis(0), "original");
        var cluster = Assert.Single(profile.Clusters);
        profile.SetLocked(cluster.Id, true);
        var version = profile.Version;
        var timestamp = cluster.UpdatedAt;
        Assert.Throws<InvalidOperationException>(() => profile.BlendCluster(cluster.Id, Axis(1), .4));
        Assert.Equal(version, profile.Version);
        Assert.Equal(timestamp, cluster.UpdatedAt);
        Assert.Equal(Axis(0), cluster.Centroid);
        profile.SetLocked(cluster.Id, false);
        version = profile.Version;
        Assert.Throws<ArgumentException>(() => profile.BlendCluster(cluster.Id, Axis(1), double.NaN));
        Assert.Throws<ArgumentException>(() => profile.BlendCluster(cluster.Id, new float[512], .4));
        Assert.Equal(version, profile.Version);
        profile.BlendCluster(cluster.Id, Axis(1), .4);
        Assert.Equal(version + 1, profile.Version);
        Assert.Equal("original", cluster.Label);
        Assert.Equal("image", cluster.Source);
        Assert.Equal(1, cluster.Weight);
        Assert.False(cluster.Locked);
    }

    [Fact]
    public async Task Endpoints_EditPersistReadRepresentatives_ProtectOwnershipAndCapacity()
    {
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var user = new Profile { Id = Guid.NewGuid(), Username = "taste-editor" };
        var author = new Profile { Id = Guid.NewGuid(), Username = "author" };
        db.Profiles.AddRange(user, author);
        var posts = Enumerable.Range(0, 5).Select(i => new Post {
            Id = Guid.NewGuid(), Profile = author, ProfileId = author.Id, Privacy = PrivacyLevel.Public,
            IsArchived = i == 0, CreatedAt = DateTime.UtcNow,
            PostMedias = [new PostMedia { Id = Guid.NewGuid(), Url = $"/seed-assets/{i}.jpg", Format = "jpg", PublicId = $"test-{i}" }]
        }).ToArray();
        db.Posts.AddRange(posts);
        await db.SaveChangesAsync();
        using var http = new HttpClient(new VectorHttp(posts.Select(p => p.Id).ToArray())) { BaseAddress = new Uri("http://vector") };
        using var repositories = new ServiceCollection().AddSingleton(db).AddContentDiscoveryModule().BuildServiceProvider();
        var repository = repositories.GetRequiredService<ITasteProfileRepository>();
        var editor = new TasteEditor(db, repository, new TasteCandidateSource(http), http, Microsoft.Extensions.Options.Options.Create(new TasteLikeOptions { Alpha = .4, Tau = .7 }));
        var services = new ServiceCollection().AddSingleton<ITasteEditor>(editor);
        services.AddMediatR(c => c.RegisterServicesFromAssembly(typeof(TasteProfileQuery).Assembly));
        using var provider = services.BuildServiceProvider();
        var controller = new TasteProfileController(provider.GetRequiredService<IMediator>()) {
            ControllerContext = new() { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(
                new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user.Id.ToString())], "test")) } }
        };
        Assert.Empty(Assert.IsType<TasteProfileView>(Assert.IsType<OkObjectResult>(await controller.Profile(default)).Value).Clusters);
        Assert.Equal(400, (await controller.Images(new([]), default) as ObjectResult)!.StatusCode);
        Assert.Equal(400, (await controller.Keyword(new(" "), default) as ObjectResult)!.StatusCode);
        Assert.Equal(400, (await controller.Images(new([posts[0].Id]), default) as ObjectResult)!.StatusCode);
        var emptyMatch = Assert.IsType<TasteMatchView>(Assert.IsType<OkObjectResult>(await controller.Match(new([posts[1].Id]), default)).Value);
        Assert.Null(emptyMatch.ClusterId);
        Assert.Null(emptyMatch.Label);
        Assert.Null(emptyMatch.Similarity);
        Assert.Equal(.7, emptyMatch.Threshold);
        foreach (Guid[]? invalid in new Guid[]?[] { null, [], [Guid.Empty], [posts[1].Id, posts[1].Id], Enumerable.Range(0, 11).Select(_ => Guid.NewGuid()).ToArray() })
        {
            Assert.Equal(400, (await controller.Match(new(invalid), default) as ObjectResult)!.StatusCode);
            Assert.Equal(400, (await controller.AddImages(Guid.NewGuid(), new(invalid), default) as ObjectResult)!.StatusCode);
        }
        Assert.Equal(400, (await controller.Match(new([posts[0].Id]), default) as ObjectResult)!.StatusCode);
        Assert.Equal(404, (await controller.AddImages(Guid.NewGuid(), new([posts[1].Id]), default) as ObjectResult)!.StatusCode);
        Assert.Equal(200, (await controller.Images(new([posts[1].Id, posts[2].Id]), default) as ObjectResult)!.StatusCode);
        var profile = (await repository.ReadAsync(user.Id, default))!;
        var first = Assert.Single(profile.Clusters);
        Assert.Equal("image", first.Source);
        Assert.InRange(first.Centroid[0], .70710f, .70711f);
        Assert.Equal(409, (await controller.Delete(first.Id, default) as ObjectResult)!.StatusCode);
        Assert.Equal(404, (await controller.Patch(Guid.NewGuid(), new("other", true), default) as ObjectResult)!.StatusCode);
        Assert.Equal(400, (await controller.Patch(first.Id, new(null, null), default) as ObjectResult)!.StatusCode);
        Assert.Equal(400, (await controller.Patch(first.Id, new(new string('x', 41), null), default) as ObjectResult)!.StatusCode);
        Assert.Equal(200, (await controller.Patch(first.Id, new("Biển", true), default) as ObjectResult)!.StatusCode);
        profile = (await repository.ReadAsync(user.Id, default))!;
        Assert.Equal(2, profile.Version);
        var lockedResult = Assert.IsType<ObjectResult>(await controller.AddImages(first.Id, new([posts[1].Id]), default));
        Assert.Equal(409, lockedResult.StatusCode);
        Assert.Contains("TASTE_CLUSTER_LOCKED", System.Text.Json.JsonSerializer.Serialize(lockedResult.Value));
        Assert.Null(Assert.IsType<TasteMatchView>(Assert.IsType<OkObjectResult>(await controller.Match(new([posts[1].Id]), default)).Value).ClusterId);
        var locked = Assert.Single(profile.Clusters);
        var before = locked.Centroid;
        profile.ApplyLike(Axis(0));
        Assert.Equal(before, locked.Centroid);
        Assert.Equal(2, profile.Version);
        var view = Assert.IsType<TasteProfileView>(Assert.IsType<OkObjectResult>(await controller.Profile(default)).Value);
        Assert.Equal(posts.Skip(1).Take(3).Select(p => p.Id), view.Clusters[0].Images.Select(p => p.PostId));
        for (var i = 0; i < 4; i++) Assert.Equal(200, (await controller.Keyword(new("sea"), default) as ObjectResult)!.StatusCode);
        var full = (await controller.Keyword(new("mountain"), default) as ObjectResult)!;
        var match = Assert.IsType<TasteMatchView>(Assert.IsType<OkObjectResult>(await controller.Match(new([posts[1].Id]), default)).Value);
        Assert.NotNull(match.ClusterId);
        Assert.NotEqual(first.Id, match.ClusterId);
        profile = (await repository.ReadAsync(user.Id, default))!;
        var target = profile.Clusters.First(c => !c.Locked);
        var beforeBlend = target.Centroid;
        var weight = target.Weight;
        var count = profile.Clusters.Count;
        Assert.Equal(200, (await controller.AddImages(target.Id, new([posts[1].Id, posts[2].Id]), default) as ObjectResult)!.StatusCode);
        var blended = (await repository.ReadAsync(user.Id, default))!.Clusters.Single(c => c.Id == target.Id);
        var raw = beforeBlend.Select((x, i) => .6 * x + .4 * (i is 0 or 1 ? .5 : 0)).ToArray();
        var norm = Math.Sqrt(raw.Sum(x => x * x));
        for (var i = 0; i < 512; i++) Assert.InRange(Math.Abs(blended.Centroid[i] - raw[i] / norm), 0, 1e-6);
        Assert.InRange(blended.Centroid.Sum(x => (double)x * x), .999999, 1.000001);
        Assert.Equal(weight, blended.Weight);
        Assert.Equal(target.Label, blended.Label);
        Assert.False(blended.Locked);
        Assert.Equal(count, (await repository.ReadAsync(user.Id, default))!.Clusters.Count);
        var nearest = Assert.IsType<TasteMatchView>(Assert.IsType<OkObjectResult>(await controller.Match(new([posts[1].Id, posts[2].Id]), default)).Value);
        Assert.Equal(target.Id, nearest.ClusterId);
        Assert.Equal(409, full.StatusCode);
        Assert.Contains("TASTE_PROFILE_FULL", System.Text.Json.JsonSerializer.Serialize(full.Value));
        Assert.Equal(409, (await controller.Images(new([posts[1].Id]), default) as ObjectResult)!.StatusCode);
        Assert.Equal(200, (await controller.Delete(first.Id, default) as ObjectResult)!.StatusCode);
        db.ChangeTracker.Clear();
        profile = (await repository.ReadAsync(user.Id, default))!;
        Assert.Equal(4, profile.Clusters.Count);
        Assert.DoesNotContain(profile.Clusters, c => c.Id == first.Id);
        Assert.InRange(profile.Clusters.Sum(c => c.Weight), .999999, 1.000001);
        Assert.Equal(404, (await controller.Delete(first.Id, default) as ObjectResult)!.StatusCode);
        var foreign = TasteProfile.CreateWithCluster(Guid.NewGuid(), "keyword", Axis(0), "foreign");
        db.Add(foreign); await db.SaveChangesAsync();
        Assert.Equal(404, (await controller.Delete(foreign.Clusters.Single().Id, default) as ObjectResult)!.StatusCode);
    }

    [Fact]
    public void ValidatesInputBeforeAnyMutation()
    {
        var user = Guid.NewGuid(); var id = Guid.NewGuid();
        EditTasteCommand[] invalid = [
            new(user, TasteEdit.Images), new(user, TasteEdit.Images, PostIds: [id, id]),
            new(user, TasteEdit.Images, PostIds: [Guid.Empty]),
            new(user, TasteEdit.Images, PostIds: Enumerable.Range(0, 11).Select(_ => Guid.NewGuid()).ToArray()),
            new(user, TasteEdit.Keyword, Text: new string('x', 4097)), new(user, TasteEdit.Delete),
            new(user, TasteEdit.Patch, id, new string('x', 41), true)
        ];
        foreach (var command in invalid) Assert.Equal(400, Assert.Throws<TasteEditException>(() => TasteEditor.Validate(command)).StatusCode);
        var profile = TasteProfile.CreateWithCluster(user, "image", Axis(0), "original");
        Assert.Throws<ArgumentException>(() => profile.PatchCluster(profile.Clusters.Single().Id, new string('x', 41), true));
        Assert.False(profile.Clusters.Single().Locked);
        Assert.Equal(1, profile.Version);
    }

    [Fact]
    public async Task MapsConcurrencyAndUpstreamFailureToStandardErrors()
    {
        var services = new ServiceCollection().AddSingleton<ITasteEditor>(new FailingEditor());
        services.AddMediatR(c => c.RegisterServicesFromAssembly(typeof(TasteProfileQuery).Assembly));
        using var provider = services.BuildServiceProvider();
        var controller = new TasteProfileController(provider.GetRequiredService<IMediator>()) {
            ControllerContext = new() { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(
                new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString())], "test")) } }
        };
        var conflict = Assert.IsType<ObjectResult>(await controller.Keyword(new("sea"), default));
        Assert.Equal(409, conflict.StatusCode);
        Assert.Contains("CONCURRENCY_CONFLICT", System.Text.Json.JsonSerializer.Serialize(conflict.Value));
        var unavailable = Assert.IsType<ObjectResult>(await controller.Profile(default));
        Assert.Equal(503, unavailable.StatusCode);
        Assert.Contains("TASTE_UNAVAILABLE", System.Text.Json.JsonSerializer.Serialize(unavailable.Value));
    }

    [Fact]
    public async Task PublicPostFromFollowersOnlyAuthor_IsVisibleToNonFollower_WhilePrivateAndFollowersPostsAreRejected()
    {
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var viewer = new Profile { Id = Guid.NewGuid(), Username = "viewer" };
        var author = new Profile { Id = Guid.NewGuid(), Username = "followers-author", PrivacyLevel = PrivacyLevel.Followers };
        db.Profiles.AddRange(viewer, author);
        var publicPost = new Post
        {
            Id = Guid.NewGuid(), Profile = author, ProfileId = author.Id, Privacy = PrivacyLevel.Public,
            CreatedAt = DateTime.UtcNow,
            PostMedias = [new PostMedia { Id = Guid.NewGuid(), Url = "/seed-assets/pub.jpg", Format = "jpg", PublicId = "pub" }]
        };
        var followersPost = new Post
        {
            Id = Guid.NewGuid(), Profile = author, ProfileId = author.Id, Privacy = PrivacyLevel.Followers,
            CreatedAt = DateTime.UtcNow,
            PostMedias = [new PostMedia { Id = Guid.NewGuid(), Url = "/seed-assets/fol.jpg", Format = "jpg", PublicId = "fol" }]
        };
        var privatePost = new Post
        {
            Id = Guid.NewGuid(), Profile = author, ProfileId = author.Id, Privacy = PrivacyLevel.Private,
            CreatedAt = DateTime.UtcNow,
            PostMedias = [new PostMedia { Id = Guid.NewGuid(), Url = "/seed-assets/prv.jpg", Format = "jpg", PublicId = "prv" }]
        };
        db.Posts.AddRange(publicPost, followersPost, privatePost);
        await db.SaveChangesAsync();

        using var http = new HttpClient(new VectorHttp([publicPost.Id])) { BaseAddress = new Uri("http://vector") };
        using var repositories = new ServiceCollection().AddSingleton(db).AddContentDiscoveryModule().BuildServiceProvider();
        var repository = repositories.GetRequiredService<ITasteProfileRepository>();
        var editor = new TasteEditor(db, repository, new TasteCandidateSource(http), http,
            Microsoft.Extensions.Options.Options.Create(new TasteLikeOptions { Alpha = .4, Tau = .7 }));
        var services = new ServiceCollection().AddSingleton<ITasteEditor>(editor);
        services.AddMediatR(c => c.RegisterServicesFromAssembly(typeof(TasteProfileQuery).Assembly));
        using var provider = services.BuildServiceProvider();
        var controller = new TasteProfileController(provider.GetRequiredService<IMediator>())
        {
            ControllerContext = new()
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, viewer.Id.ToString())], "test"))
                }
            }
        };

        Assert.Equal(400, (await controller.Images(new([followersPost.Id]), default) as ObjectResult)!.StatusCode);
        Assert.Equal(400, (await controller.Images(new([privatePost.Id]), default) as ObjectResult)!.StatusCode);
        Assert.Equal(200, (await controller.Images(new([publicPost.Id]), default) as ObjectResult)!.StatusCode);
        var match = Assert.IsType<TasteMatchView>(Assert.IsType<OkObjectResult>(await controller.Match(new([publicPost.Id]), default)).Value);
        Assert.NotNull(match.ClusterId);
    }

    private sealed class FailingEditor : ITasteEditor
    {
        public Task<TasteMatchView> MatchAsync(Guid userId, Guid[]? postIds, CancellationToken ct) => throw new HttpRequestException();
        public Task<TasteProfileView> ReadAsync(Guid userId, CancellationToken ct) => throw new HttpRequestException();
        public Task<TasteProfile> EditAsync(EditTasteCommand command, CancellationToken ct) => throw new DbUpdateConcurrencyException();
    }

    private sealed class VectorHttp(Guid[] ids) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            object result = request.RequestUri!.AbsolutePath switch {
                "/embed/text" => new { vector = Axis(2) },
                "/embed/posts" => new { items = ids.Select((id, i) => new { postId = id, vector = Axis(i == 2 ? 1 : 0) }) },
                _ => new { items = ids.Select((id, i) => new { postId = id, score = 1 - i * .1 }) }
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(result) });
        }
    }
}
