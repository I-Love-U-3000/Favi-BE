using Favi_BE.API.Application.ContentDiscovery;
using Favi_BE.API.DependencyInjection;
using Favi_BE.Modules.ContentDiscovery.Application.Feed;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Favi_BE.UnitTests;

public class TasteFeedFlagTests
{
    private sealed class Environment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "C14Tests";
        public string ContentRootPath { get; set; } = ".";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    [Fact]
    public async Task DevelopmentDefaultReloadAndDisabledPathDoNotTouchDependencies()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton<IHostEnvironment>(new Environment());
        services.AddContentDiscoveryModule();
        using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<TasteFeedOptions>>();
        Assert.True(monitor.CurrentValue.Enabled);
        config["TasteFeed:Enabled"] = "false";
        config.Reload();
        Assert.False(monitor.CurrentValue.Enabled);
        var pipeline = new TasteFeedPipeline(null!, null!, null!, null!, null!, null!, monitor,
            NullLogger<TasteFeedPipeline>.Instance);
        var page = await pipeline.GetAsync(Guid.NewGuid(), 1, 20,
            () => throw new InvalidOperationException("Disabled feed must use the caller's legacy path"),
            _ => throw new InvalidOperationException("Disabled feed must not hydrate"), default);
        Assert.Null(page);
    }
}
