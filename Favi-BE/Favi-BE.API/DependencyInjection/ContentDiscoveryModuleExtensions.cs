using Favi_BE.API.Application.ContentDiscovery;
using Favi_BE.Modules.ContentDiscovery;
using Favi_BE.Modules.ContentDiscovery.Application.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Favi_BE.Modules.ContentDiscovery.Application.Onboarding;

namespace Favi_BE.API.DependencyInjection;

public static class ContentDiscoveryModuleDiExtensions
{
    public static IServiceCollection AddContentDiscoveryModule(this IServiceCollection services)
    {
        services.AddScoped<IContentDiscoveryQueryReader, ContentDiscoveryQueryReaderAdapter>();
        services.AddScoped<IColdStartQueryReader, ColdStartQueryReader>();
        services.AddScoped<IGraphCandidateSource, PostgresGraphCandidateSource>();
        services.AddScoped<ITasteProfileRepository, TasteProfileRepository>();
        services.AddScoped<Favi_BE.BuildingBlocks.Application.Inbox.IInboxConsumer, PostLikeTasteConsumer>();
        services.AddOptions<TasteLikeOptions>().BindConfiguration("TasteFeed")
            .Validate(o => double.IsFinite(o.Alpha) && o.Alpha > 0 && o.Alpha <= 1 &&
                double.IsFinite(o.Tau) && o.Tau >= -1 && o.Tau <= 1, "Invalid TasteFeed Alpha/Tau")
            .ValidateOnStart();
        services.AddHttpClient<ITasteOnboarding, TasteOnboarding>((sp, client) =>
        {
            client.BaseAddress = new Uri(sp.GetRequiredService<IConfiguration>()["VectorIndex:BaseUrl"]
                ?? "http://vector-index-api:8080");
            client.Timeout = TimeSpan.FromSeconds(90);
        });
        services.AddHttpClient<ITasteEditor, TasteEditor>((sp, client) =>
        {
            client.BaseAddress = new Uri(sp.GetRequiredService<IConfiguration>()["VectorIndex:BaseUrl"]
                ?? "http://vector-index-api:8080");
            client.Timeout = TimeSpan.FromSeconds(15);
        });



        services.AddOptions<Favi_BE.Modules.ContentDiscovery.Application.Feed.TasteFeedOptions>()
            .Configure<IHostEnvironment>((o, env) => o.Enabled = env.IsDevelopment())
            .BindConfiguration("TasteFeed")
            .Validate(o => o.TasteCandidates > 0 && o.TasteCandidates <= 1000 && o.SocialCandidates > 0 &&
                o.SocialCandidates <= 1000 && o.ExplorationCandidates > 0 && o.ExplorationCandidates <= 1000 &&
                o.TasteCandidates + o.SocialCandidates + o.ExplorationCandidates <= 1000 &&
                double.IsFinite(o.RecentHours) && o.RecentHours > 0 && o.LowImpressions > 0 &&
                o.Lambda >= 0 && o.Lambda <= 1 && o.ExplorationSlots >= 0 &&
                double.IsFinite(o.TasteWeight) && o.TasteWeight >= 0 && double.IsFinite(o.RecencyWeight) &&
                o.RecencyWeight >= 0 && double.IsFinite(o.SocialWeight) && o.SocialWeight >= 0 &&
                double.IsFinite(o.UcbCoefficient) && o.UcbCoefficient >= 0, "Invalid TasteFeed settings");
        services.AddHttpClient<TasteCandidateSource>((sp, client) =>
        {
            var config = sp.GetRequiredService<IConfiguration>();
            client.BaseAddress = new Uri(config["VectorIndex:BaseUrl"] ?? "http://vector-index-api:8080");
            client.Timeout = TimeSpan.FromSeconds(15);
        });
        services.AddScoped<SocialCandidateSource>();
        services.AddScoped<ExplorationCandidateSource>();
        services.AddScoped<CandidateFilter>();
        services.AddScoped<FeedImpressions>();
        services.AddScoped<TasteFeedPipeline>();
        return services;
    }
}
