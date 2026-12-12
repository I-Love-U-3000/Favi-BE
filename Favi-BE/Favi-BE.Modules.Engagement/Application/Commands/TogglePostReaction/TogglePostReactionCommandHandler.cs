using Favi_BE.BuildingBlocks.Application.Events;
using Favi_BE.Modules.Engagement.Application.Contracts;
using Favi_BE.Modules.Engagement.Application.Contracts.WriteModels;
using Favi_BE.Modules.Engagement.Application.Responses;
using Favi_BE.Modules.Engagement.Domain;
using Favi_BE.Modules.Engagement.Domain.Events;
using MediatR;

namespace Favi_BE.Modules.Engagement.Application.Commands.TogglePostReaction;

internal sealed class TogglePostReactionCommandHandler : IRequestHandler<TogglePostReactionCommand, ReactionCommandResult>
{
    private readonly IEngagementCommandRepository _repo;
    private readonly IDomainEventRegistry _domainEvents;

    public TogglePostReactionCommandHandler(
        IEngagementCommandRepository repo,
        IDomainEventRegistry domainEvents)
    {
        _repo = repo;
        _domainEvents = domainEvents;
    }

    public async Task<ReactionCommandResult> Handle(TogglePostReactionCommand request, CancellationToken cancellationToken)
    {
        if (!await _repo.PostExistsAsync(request.PostId, cancellationToken))
            return ReactionCommandResult.Fail("POST_NOT_FOUND", "Bài viết không tồn tại.");

        var existing = await _repo.GetPostReactionByActorAsync(request.ActorId, request.PostId, cancellationToken);

        if (existing is null)
        {
            await _repo.AddReactionAsync(new ReactionWriteData(
                Id: Guid.NewGuid(),
                ProfileId: request.ActorId,
                PostId: request.PostId,
                CommentId: null,
                CollectionId: null,
                RepostId: null,
                Type: request.Type,
                CreatedAt: DateTime.UtcNow), cancellationToken);

            try
            {
                await _repo.SaveAsync(cancellationToken);
                _domainEvents.Raise(new PostReactionAddedDomainEvent(request.ActorId, request.PostId, DateTime.UtcNow, request.Type));
                return ReactionCommandResult.Added(request.Type);
            }
            catch (Exception ex) when (ex.GetType().Name.Contains("DbUpdateException") || ex.InnerException?.Message.Contains("23505") == true)
            {
                var current = await _repo.GetPostReactionByActorAsync(request.ActorId, request.PostId, cancellationToken);
                if (current is not null)
                {
                    return ReactionCommandResult.Added(current.Type);
                }
                throw;
            }
        }

        if (existing.Type == request.Type)
        {
            await _repo.RemoveReactionAsync(existing.Id, cancellationToken);
            await _repo.SaveAsync(cancellationToken);
            return ReactionCommandResult.RemovedReaction();
        }

        await _repo.UpdateReactionTypeAsync(existing.Id, request.Type, cancellationToken);
        await _repo.SaveAsync(cancellationToken);
        return ReactionCommandResult.Changed(request.Type);
    }
}
