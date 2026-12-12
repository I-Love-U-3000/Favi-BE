using System.Text.Json;
using Favi_BE.BuildingBlocks.Application.Data;
using Favi_BE.BuildingBlocks.Application.Inbox;
using Favi_BE.Data;
using Favi_BE.Modules.ContentDiscovery.Application.Contracts;
using Favi_BE.Modules.ContentDiscovery.Domain.Taste;
using Favi_BE.Modules.Notifications.Domain.Events;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Favi_BE.API.Application.ContentDiscovery;

public sealed class PostLikeTasteConsumer(IServiceScopeFactory scopeFactory,
    TasteCandidateSource vectors, IOptions<TasteLikeOptions> settings) : IInboxConsumer
{
    public string MessageType => typeof(PostReactionToggledIntegrationEvent).FullName!;

    public async Task HandleAsync(string messageId, string payload, CancellationToken cancellationToken = default)
    {
        var reaction = JsonSerializer.Deserialize<PostReactionToggledIntegrationEvent>(payload)
            ?? throw new InvalidOperationException("Invalid post reaction event.");
        const string consumer = nameof(PostLikeTasteConsumer);
        // Isolate rollback/tracked aggregates from the outbox batch and other consumers.
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (await db.InboxMessages.AsNoTracking().AnyAsync(m => m.MessageId == messageId &&
                m.Consumer == consumer && m.Status == InboxMessageStatus.Processed, cancellationToken)) return;

        float[]? embedding = null;
        string? label = null;
        if (reaction.ReactionType == "Like")
        {
            var embeddings = await vectors.EmbeddingsAsync([reaction.PostId], cancellationToken);
            if (!embeddings.TryGetValue(reaction.PostId, out embedding))
                throw new InvalidOperationException("Post embedding is unavailable.");
            try { label = await TasteClusterLabels.ResolveAsync(db, vectors, embedding, cancellationToken); }
            catch (HttpRequestException) { label = TasteClusterLabels.FromTags([]); }
        }

        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            // Each transient retry needs fresh tracked state after a possible rollback.
            await using var attempt = scopeFactory.CreateAsyncScope();
            var attemptDb = attempt.ServiceProvider.GetRequiredService<AppDbContext>();
            var inbox = attempt.ServiceProvider.GetRequiredService<IInbox>();
            await using var transaction = await attemptDb.Database.BeginTransactionAsync(cancellationToken);
            if (!await inbox.TryStartProcessingAsync(messageId, consumer, MessageType, payload, cancellationToken)) return;
            if (embedding is not null)
            {
                var repository = attempt.ServiceProvider.GetRequiredService<ITasteProfileRepository>();
                var profile = await repository.FindForUpdateAsync(reaction.ActorId, cancellationToken);
                var previousIds = profile?.Clusters.Select(c => c.Id).ToHashSet() ?? [];
                if (profile is null)
                {
                    profile = TasteProfile.CreateFromLike(reaction.ActorId, embedding);
                    repository.Add(profile);
                }
                else profile.ApplyLike(embedding, settings.Value.Alpha, settings.Value.Tau);
                profile.NameMissingClusters(profile.Clusters.Where(c => !previousIds.Contains(c.Id))
                    .ToDictionary(c => c.Id, _ => label!), partOfMutation: true);
                await repository.SaveChangesAsync(cancellationToken);
            }
            await inbox.MarkProcessedAsync(messageId, consumer, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        });
        // Failure rolls back both taste state and inbox; the outbox retries the event.
    }
}
