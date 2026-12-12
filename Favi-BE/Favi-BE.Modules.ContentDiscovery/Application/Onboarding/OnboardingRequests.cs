using Favi_BE.BuildingBlocks.Application.Messaging;
using Favi_BE.Modules.ContentDiscovery.Domain.Taste;
using MediatR;

namespace Favi_BE.Modules.ContentDiscovery.Application.Onboarding;

public sealed record OnboardingImage(Guid PostId, string MediaUrl, int GroupIndex);
public interface ITasteOnboarding
{
    Task<IReadOnlyList<OnboardingImage>> GridAsync(CancellationToken ct);
    Task<TasteProfile> SubmitAsync(Guid userId, Guid[]? postIds, CancellationToken ct);
    Task<bool> CompletedAsync(Guid userId, CancellationToken ct);
}

public sealed record OnboardingGridQuery : IQuery<IReadOnlyList<OnboardingImage>>;
public sealed record OnboardingStatusQuery(Guid UserId) : IQuery<bool>;
public sealed record SubmitOnboardingCommand(Guid UserId, Guid[]? PostIds) : ICommand<TasteProfile>;

internal sealed class OnboardingGridHandler(ITasteOnboarding onboarding)
    : IRequestHandler<OnboardingGridQuery, IReadOnlyList<OnboardingImage>>
{
    public Task<IReadOnlyList<OnboardingImage>> Handle(OnboardingGridQuery request, CancellationToken ct)
        => onboarding.GridAsync(ct);
}
internal sealed class OnboardingStatusHandler(ITasteOnboarding onboarding)
    : IRequestHandler<OnboardingStatusQuery, bool>
{
    public Task<bool> Handle(OnboardingStatusQuery request, CancellationToken ct)
        => onboarding.CompletedAsync(request.UserId, ct);
}
internal sealed class SubmitOnboardingHandler(ITasteOnboarding onboarding)
    : IRequestHandler<SubmitOnboardingCommand, TasteProfile>
{
    public Task<TasteProfile> Handle(SubmitOnboardingCommand request, CancellationToken ct)
        => onboarding.SubmitAsync(request.UserId, request.PostIds, ct);
}
