using Favi_BE.API.DependencyInjection;
using Favi_BE.Data;
using Favi_BE.Modules.ContentDiscovery.Application.Contracts;
using Favi_BE.Modules.ContentDiscovery.Domain.Taste;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Favi_BE.UnitTests;

public class TasteProfilePersistenceTests
{
    private static float[] Axis(int axis)
    {
        var result = new float[512];
        result[axis] = 1;
        return result;
    }

    private static TasteProfile Create(Guid profileId) => TasteProfile.CreateFromOnboarding(profileId,
        new[] { 0, 0, 0, 1, 1, 1 }.Select(Axis).ToArray(), Enumerable.Range(0, 8).Select(Axis).ToArray());

    [Fact]
    public async Task Repository_RoundTripsOwnedClusters_AndReadsWithoutTracking()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var connection = Environment.GetEnvironmentVariable("C11_TEST_CONNECTION");
        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(options =>
        {
            if (connection is null) options.UseInMemoryDatabase(Guid.NewGuid().ToString());
            else options.UseNpgsql(connection, o => o.CommandTimeout(15));
        });
        services.AddContentDiscoveryModule();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await using var transaction = connection is null ? null : await db.Database.BeginTransactionAsync(ct);
        var profileId = connection is null ? Guid.NewGuid() : await db.Profiles.AsNoTracking()
            .Where(p => !db.TasteProfiles.Any(t => t.ProfileId == p.Id)).Select(p => p.Id).FirstAsync(ct);
        var repository = scope.ServiceProvider.GetRequiredService<ITasteProfileRepository>();
        var profile = Create(profileId);
        repository.Add(profile);
        await repository.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();

        var read = await repository.ReadAsync(profileId, ct);
        Assert.NotNull(read);
        Assert.Equal(2, read.Clusters.Count);
        Assert.Empty(db.ChangeTracker.Entries());
        Assert.Equal(profile.Clusters.First().Centroid, read.Clusters.Single(c => c.Id == profile.Clusters.First().Id).Centroid);

        var tracked = (await repository.FindForUpdateAsync(profileId, ct))!;
        var removedId = tracked.Clusters.First().Id;
        tracked.Remove(removedId);
        var survivor = tracked.Clusters.Single();
        tracked.ApplyLike(Axis(1));
        tracked.Rename(survivor.Id, "Biển xanh");
        tracked.SetLocked(survivor.Id, true);
        await repository.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        read = await repository.ReadAsync(profileId, ct);
        Assert.NotNull(read);
        Assert.Equal(tracked.Version, read.Version);
        var stored = Assert.Single(read.Clusters);
        Assert.Equal(survivor.Id, stored.Id);
        Assert.Equal(survivor.Centroid, stored.Centroid);
        Assert.Equal("Biển xanh", stored.Label);
        Assert.True(stored.Locked);
        Assert.Equal(survivor.UpdatedAt.Ticks / 10, stored.UpdatedAt.Ticks / 10);
        Assert.Equal(1, stored.Weight);
        Assert.False(await db.Set<TasteCluster>().AnyAsync(c => c.Id == removedId, ct));
        if (transaction is not null) await transaction.RollbackAsync(ct);
    }

    [Fact]
    public async Task VersionToken_RejectsStaleAggregateUpdate()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var first = new AppDbContext(options);
        var profile = Create(Guid.NewGuid());
        first.TasteProfiles.Add(profile);
        await first.SaveChangesAsync();
        await using var second = new AppDbContext(options);
        var stale = await second.TasteProfiles.Include(p => p.Clusters).SingleAsync();
        profile.Rename(profile.Clusters.First().Id, "first");
        await first.SaveChangesAsync();
        stale.Rename(stale.Clusters.First().Id, "stale");
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => second.SaveChangesAsync());
    }
}
