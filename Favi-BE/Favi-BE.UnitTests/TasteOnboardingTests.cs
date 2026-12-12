using Favi_BE.Modules.ContentDiscovery.Application.Onboarding;
using Favi_BE.Modules.ContentDiscovery.Domain.Taste;
using Favi_BE.Controllers;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;
using Favi_BE.Data;
using Favi_BE.API.DependencyInjection;
using Favi_BE.Modules.ContentDiscovery.Application.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Favi_BE.UnitTests;

public sealed class TasteOnboardingTests
{
    [Fact]
    public async Task Replacement_PersistsNewClusters_AndIncrementsVersionExactlyOnce()
    {
        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(Guid.NewGuid().ToString()));
        services.AddContentDiscoveryModule();
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<ITasteProfileRepository>();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var centers = Enumerable.Range(0, 8).Select(Axis).ToArray();
        var profile = TasteProfile.CreateFromOnboarding(Guid.NewGuid(), Enumerable.Repeat(Axis(0), 6).ToArray(), centers);
        repository.Add(profile);
        await repository.SaveChangesAsync(default);
        var oldIds = profile.Clusters.Select(c => c.Id).ToArray();
        profile.ReplaceFromOnboarding(Enumerable.Repeat(Axis(1), 6).ToArray(), centers);
        await repository.SaveChangesAsync(default);
        // TransactionBehavior performs a second SaveChanges after the handler.
        await repository.SaveChangesAsync(default);
        db.ChangeTracker.Clear();
        var stored = (await repository.ReadAsync(profile.ProfileId, default))!;
        Assert.Equal(2, stored.Version);
        Assert.Equal(Axis(1), Assert.Single(stored.Clusters).Centroid);
        Assert.False(await db.Set<TasteCluster>().AnyAsync(c => oldIds.Contains(c.Id)));
    }

    [Fact]
    public async Task Endpoints_DispatchForAuthenticatedUser_AndMapValidationAndDependencyErrors()
    {
        var port = new FakeOnboarding();
        var services = new ServiceCollection();
        services.AddSingleton<ITasteOnboarding>(port);
        services.AddMediatR(c => c.RegisterServicesFromAssembly(typeof(OnboardingGridQuery).Assembly));
        using var provider = services.BuildServiceProvider();
        var userId = Guid.NewGuid();
        var controller = new TasteOnboardingController(provider.GetRequiredService<IMediator>())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim(ClaimTypes.NameIdentifier, userId.ToString())], "test"))
            } }
        };
        Assert.IsType<OkObjectResult>(await controller.Grid(default));
        Assert.IsType<OkObjectResult>(await controller.Status(default));
        Assert.Equal(userId, port.UserId);
        Assert.IsType<BadRequestObjectResult>(await controller.Submit(new(null), default));
        var ids = Enumerable.Range(0, 6).Select(_ => Guid.NewGuid()).ToArray();
        Assert.IsType<OkObjectResult>(await controller.Submit(new(ids), default));
        Assert.Equal(userId, port.UserId);
        port.Unavailable = true;
        Assert.Equal(503, Assert.IsType<ObjectResult>(await controller.Grid(default)).StatusCode);
    }

    private sealed class FakeOnboarding : ITasteOnboarding
    {
        public Guid UserId { get; private set; }
        public bool Unavailable { get; set; }
        public Task<IReadOnlyList<OnboardingImage>> GridAsync(CancellationToken ct)
            => Unavailable ? throw new HttpRequestException() : Task.FromResult<IReadOnlyList<OnboardingImage>>([]);
        public Task<bool> CompletedAsync(Guid userId, CancellationToken ct)
        { UserId = userId; return Task.FromResult(false); }
        public Task<TasteProfile> SubmitAsync(Guid userId, Guid[]? postIds, CancellationToken ct)
        {
            UserId = userId;
            if (postIds is null) throw new ArgumentException();
            return Task.FromResult(TasteProfile.CreateFromOnboarding(userId,
                Enumerable.Repeat(Axis(0), postIds.Length).ToArray(), Enumerable.Range(0, 8).Select(Axis).ToArray()));
        }
    }

    private static float[] Axis(int i)
    {
        var vector = new float[512];
        vector[i] = 1;
        return vector;
    }

    [Fact]
    public void KMeans_SeparatesEightSyntheticGroups_Deterministically()
    {
        var random = new Random(42);
        var samples = Enumerable.Range(0, 8).SelectMany(group => Enumerable.Range(0, 20).Select(_ =>
        {
            var vector = Axis(group);
            for (var d = 8; d < 512; d++) vector[d] = (float)(random.NextDouble() * .002);
            return vector;
        })).ToArray();
        var centers = OnboardingKMeans.Fit(samples);
        Assert.Equal(8, centers.Length);
        Assert.Equal(Enumerable.Range(0, 8), centers.Select(c => Array.IndexOf(c, c.Max())).Order());
        foreach (var center in centers) Assert.InRange(center.Sum(x => (double)x * x), .99999, 1.00001);
        Assert.All(centers.Zip(OnboardingKMeans.Fit(samples)), pair => Assert.Equal(pair.First, pair.Second));
    }

    [Fact]
    public void KMeans_RejectsInsufficientDegenerateAndInvalidVectors()
    {
        Assert.Throws<ArgumentException>(() => OnboardingKMeans.Fit([Axis(0)]));
        Assert.Throws<ArgumentException>(() => OnboardingKMeans.Fit(Enumerable.Repeat(Axis(0), 8).ToArray()));
        Assert.Throws<ArgumentException>(() => OnboardingKMeans.Normalize(new float[512]));
        Assert.Throws<ArgumentException>(() => OnboardingKMeans.Normalize([float.NaN]));
    }

    [Fact]
    public void ExplicitResubmission_ReplacesLockedClusters_AndIncrementsVersion()
    {
        var centers = Enumerable.Range(0, 8).Select(Axis).ToArray();
        var profile = TasteProfile.CreateFromOnboarding(Guid.NewGuid(), Enumerable.Repeat(Axis(0), 6).ToArray(), centers);
        profile.SetLocked(profile.Clusters.Single().Id, true);
        var oldId = profile.Clusters.Single().Id;
        var version = profile.Version;
        Assert.Throws<ArgumentException>(() => profile.ReplaceFromOnboarding([Axis(1)], centers));
        Assert.Equal(oldId, profile.Clusters.Single().Id);
        profile.ReplaceFromOnboarding(Enumerable.Repeat(Axis(1), 6).ToArray(), centers);
        Assert.Equal(version + 1, profile.Version);
        var cluster = Assert.Single(profile.Clusters);
        Assert.NotEqual(oldId, cluster.Id);
        Assert.False(cluster.Locked);
        Assert.Equal(Axis(1), cluster.Centroid);
        Assert.Equal(1, cluster.Weight);
    }
}
