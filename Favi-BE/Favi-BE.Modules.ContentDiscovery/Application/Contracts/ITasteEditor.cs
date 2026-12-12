using Favi_BE.BuildingBlocks.Application.Messaging;
using Favi_BE.Modules.ContentDiscovery.Domain.Taste;
using MediatR;

namespace Favi_BE.Modules.ContentDiscovery.Application.Contracts;

public sealed record TasteImage(Guid PostId, string MediaUrl);
public sealed record TasteClusterView(Guid Id, double Weight, bool Locked,
    string Label, string Source, DateTime UpdatedAt, IReadOnlyList<TasteImage> Images);
public sealed record TasteProfileView(Guid ProfileId, int Version, IReadOnlyList<TasteClusterView> Clusters)
{
    public static TasteProfileView From(TasteProfile profile) => new(profile.ProfileId, profile.Version,
        profile.Clusters.Select(c => new TasteClusterView(c.Id, c.Weight, c.Locked, c.Label,
            c.Source, c.UpdatedAt, [])).ToArray());
}
public enum TasteEdit { Delete, Patch, Images, Keyword }
public sealed record TasteProfileQuery(Guid UserId) : IQuery<TasteProfileView>;
public sealed record EditTasteCommand(Guid UserId, TasteEdit Edit, Guid ClusterId = default,
    string? Label = null, bool? Locked = null, Guid[]? PostIds = null, string? Text = null) : ICommand<TasteProfile>;

public sealed class TasteEditException(int statusCode, string code, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public string Code { get; } = code;
}

public interface ITasteEditor
{
    Task<TasteProfileView> ReadAsync(Guid userId, CancellationToken ct);
    Task<TasteProfile> EditAsync(EditTasteCommand command, CancellationToken ct);
}

internal sealed class TasteProfileHandler(ITasteEditor editor) : IRequestHandler<TasteProfileQuery, TasteProfileView>
{
    public Task<TasteProfileView> Handle(TasteProfileQuery request, CancellationToken ct)
        => editor.ReadAsync(request.UserId, ct);
}
internal sealed class EditTasteHandler(ITasteEditor editor) : IRequestHandler<EditTasteCommand, TasteProfile>
{
    public Task<TasteProfile> Handle(EditTasteCommand request, CancellationToken ct) => editor.EditAsync(request, ct);
}
