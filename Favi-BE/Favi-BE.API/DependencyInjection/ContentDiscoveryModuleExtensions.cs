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
        services.AddScoped<IGraphCandidateSource, NoGraphCandidateSource>();
        services.AddScoped<ITasteProfileRepository, TasteProfileRepository>();
        services.AddHttpClient<ITasteOnboarding, TasteOnboarding>(client =>
            client.Timeout = TimeSpan.FromSeconds(90));



        return services;
    }
}
