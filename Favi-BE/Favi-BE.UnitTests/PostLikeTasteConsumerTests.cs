using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Favi_BE.API.Application.ContentDiscovery;
using Favi_BE.API.DependencyInjection;
using Favi_BE.BuildingBlocks.Application.Data;
using Favi_BE.BuildingBlocks.Application.Inbox;
using Favi_BE.BuildingBlocks.Infrastructure.Inbox;
using Favi_BE.Data;
using Favi_BE.Modules.ContentDiscovery.Domain.Taste;
using Favi_BE.Modules.Notifications.Domain.Events;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Favi_BE.UnitTests;

public sealed class PostLikeTasteConsumerTests
{
    private static float[] Vector(float x = 1, float y = 0)
    {
        var vector = new float[512];
        vector[0] = x;
        vector[1] = y;
        return vector;
    }

    private sealed class Embeddings : HttpMessageHandler
    {
        public float[]? Vector { get; set; } = PostLikeTasteConsumerTests.Vector();
        public int Calls { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath == "/search/multi")
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { items = Array.Empty<object>() }) };
            Calls++;
            Assert.Equal("/embed/posts", request.RequestUri!.AbsolutePath);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            var id = Assert.Single(body.GetProperty("postIds").EnumerateArray()).GetGuid();
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new
            {
                items = Vector is null ? [] : new[] { new { postId = id, vector = Vector } }
            }) };
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public ServiceProvider Provider { get; }
        public Embeddings Embeddings { get; } = new();
        public PostLikeTasteConsumer Consumer { get; }
        public Guid User { get; } = Guid.NewGuid();
        public Fixture(double alpha = 0.2, double tau = 0.55)
        {
            var name = Guid.NewGuid().ToString();
            var services = new ServiceCollection();
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
            services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(name)
                .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)));
            services.AddScoped<IBuildingBlocksDbContext>(sp => sp.GetRequiredService<AppDbContext>());
            services.AddScoped<IInbox, EfCoreInbox>();
            services.AddContentDiscoveryModule();
            Provider = services.BuildServiceProvider();
            Consumer = new(Provider.GetRequiredService<IServiceScopeFactory>(),
                new TasteCandidateSource(new HttpClient(Embeddings) { BaseAddress = new Uri("http://vector") }),
                Options.Create(new TasteLikeOptions { Alpha = alpha, Tau = tau }));
        }
        public string Payload(string? type = "Like") => JsonSerializer.Serialize(new PostReactionToggledIntegrationEvent(
            Guid.NewGuid(), DateTime.UtcNow, User, Guid.NewGuid(), Guid.NewGuid(), "", "actor", null, null, type));
        public async Task<TasteProfile?> Read()
        {
            await using var scope = Provider.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<AppDbContext>().TasteProfiles.AsNoTracking()
                .Include(p => p.Clusters).SingleOrDefaultAsync(p => p.ProfileId == User);
        }
        public ValueTask DisposeAsync() => Provider.DisposeAsync();
    }

    [Fact]
    public async Task DuplicateMessage_AppliesOnce_AndFirstLikeCreatesOneCluster()
    {
        await using var f = new Fixture();
        var payload = f.Payload();
        await f.Consumer.HandleAsync("same-message", payload);
        await f.Consumer.HandleAsync("same-message", payload);
        var profile = (await f.Read())!;
        Assert.Equal(1, profile.Version);
        var cluster = Assert.Single(profile.Clusters);
        Assert.Equal("like", cluster.Source);
        Assert.Equal(1, cluster.Weight);
        Assert.Equal(Vector(), cluster.Centroid);
        Assert.Equal(1, f.Embeddings.Calls);
        await using var scope = f.Provider.CreateAsyncScope();
        var inbox = await scope.ServiceProvider.GetRequiredService<AppDbContext>().InboxMessages.SingleAsync();
        Assert.Equal(InboxMessageStatus.Processed, inbox.Status);
    }

    [Fact]
    public async Task SimilarLike_UsesEma_AndConfiguredAlphaTau()
    {
        await using var f = new Fixture(alpha: 0.4, tau: 0.5);
        await f.Consumer.HandleAsync("first", f.Payload());
        f.Embeddings.Vector = Vector(0.6f, 0.8f);
        await f.Consumer.HandleAsync("second", f.Payload());
        var profile = (await f.Read())!;
        var centroid = Assert.Single(profile.Clusters).Centroid;
        var norm = Math.Sqrt(0.84 * 0.84 + 0.32 * 0.32);
        Assert.Equal(0.84 / norm, centroid[0], 6);
        Assert.Equal(0.32 / norm, centroid[1], 6);
        Assert.Equal(2, profile.Version);
    }

    [Fact]
    public async Task DissimilarLike_CreatesCluster_AndLockedLikeDoesNotMutate()
    {
        await using var f = new Fixture();
        await f.Consumer.HandleAsync("first", f.Payload());
        await using (var scope = f.Provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var profile = await db.TasteProfiles.Include(p => p.Clusters).SingleAsync();
            profile.SetLocked(profile.Clusters.Single().Id, true);
            await db.SaveChangesAsync();
        }
        var before = (await f.Read())!;
        await f.Consumer.HandleAsync("locked", f.Payload());
        var after = (await f.Read())!;
        Assert.Equal(before.Version, after.Version);
        Assert.Equal(before.Clusters.Single().UpdatedAt, after.Clusters.Single().UpdatedAt);
        Assert.Equal(before.Clusters.Single().Centroid, after.Clusters.Single().Centroid);
        // Leave weight available for a new cluster, as required by the locked-weight invariant.
        await using (var scope = f.Provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var profile = await db.TasteProfiles.Include(p => p.Clusters).SingleAsync();
            profile.SetLocked(profile.Clusters.Single().Id, false);
            await db.SaveChangesAsync();
        }
        f.Embeddings.Vector = Vector(0, 1);
        await f.Consumer.HandleAsync("different", f.Payload());
        Assert.Equal(2, (await f.Read())!.Clusters.Count);
    }

    [Theory]
    [InlineData("Love")]
    [InlineData("Unlike")]
    [InlineData(null)]
    public async Task NonLikeOrLegacyPayload_IsIgnored(string? type)
    {
        await using var f = new Fixture();
        await f.Consumer.HandleAsync("ignored", f.Payload(type));
        Assert.Null(await f.Read());
        Assert.Equal(0, f.Embeddings.Calls);
    }

    [Fact]
    public async Task MissingEmbedding_DoesNotAcknowledge_AndCanRetry()
    {
        await using var f = new Fixture();
        var payload = f.Payload();
        f.Embeddings.Vector = null;
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Consumer.HandleAsync("retry", payload));
        Assert.Null(await f.Read());
        f.Embeddings.Vector = Vector();
        await f.Consumer.HandleAsync("retry", payload);
        Assert.NotNull(await f.Read());
    }
}
