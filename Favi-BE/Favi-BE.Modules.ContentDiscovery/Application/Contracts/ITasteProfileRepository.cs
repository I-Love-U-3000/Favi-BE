using Favi_BE.Modules.ContentDiscovery.Domain.Taste;

namespace Favi_BE.Modules.ContentDiscovery.Application.Contracts;

public interface ITasteProfileRepository
{
    Task<TasteProfile?> ReadAsync(Guid profileId, CancellationToken ct);
    Task<TasteProfile?> FindForUpdateAsync(Guid profileId, CancellationToken ct);
    void Add(TasteProfile profile);
    Task SaveChangesAsync(CancellationToken ct);
}
