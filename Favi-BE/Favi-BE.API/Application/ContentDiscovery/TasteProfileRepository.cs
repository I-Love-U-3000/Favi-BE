using Favi_BE.Data;
using Favi_BE.Modules.ContentDiscovery.Application.Contracts;
using Favi_BE.Modules.ContentDiscovery.Domain.Taste;
using Microsoft.EntityFrameworkCore;

namespace Favi_BE.API.Application.ContentDiscovery;

internal sealed class TasteProfileRepository(AppDbContext db) : ITasteProfileRepository
{
    public Task<TasteProfile?> ReadAsync(Guid profileId, CancellationToken ct)
        => db.TasteProfiles.AsNoTracking().Include(p => p.Clusters)
            .SingleOrDefaultAsync(p => p.ProfileId == profileId, ct);

    public Task<TasteProfile?> FindForUpdateAsync(Guid profileId, CancellationToken ct)
        => db.TasteProfiles.Include(p => p.Clusters).SingleOrDefaultAsync(p => p.ProfileId == profileId, ct);

    public void Add(TasteProfile profile) => db.TasteProfiles.Add(profile);

    public Task SaveChangesAsync(CancellationToken ct) => db.SaveChangesAsync(ct);
}
