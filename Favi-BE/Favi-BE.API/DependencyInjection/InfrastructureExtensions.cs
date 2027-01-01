using System;
using Favi_BE.API.HealthChecks;
using Favi_BE.API.Services;
using Favi_BE.BuildingBlocks.Infrastructure.Inbox;
using Favi_BE.BuildingBlocks.Infrastructure.Outbox;
using Favi_BE.Data;
using Favi_BE.Interfaces.Services;
using Favi_BE.Models.Dtos;
using Favi_BE.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

using Favi_BE.BuildingBlocks.Application.Redis;
using Favi_BE.BuildingBlocks.Infrastructure.Redis;
using StackExchange.Redis;

namespace Favi_BE.API.DependencyInjection;

public static class InfrastructureExtensions
{
    public static IServiceCollection AddInfrastructureExtensions(this IServiceCollection services, IConfiguration configuration, IWebHostEnvironment environment)
    {
        services.Configure<MediaCacheOptions>(configuration.GetSection("MediaCache"));
        services.Configure<RedisStreamOptions>(configuration.GetSection("Redis"));

        services.AddSingleton<IConnectionMultiplexer>(sp =>
        {
            var redisConnectionString = configuration["Redis:ConnectionString"] ?? "redis:6379";
            var redisConfig = ConfigurationOptions.Parse(redisConnectionString);
            redisConfig.AbortOnConnectFail = false;
            return ConnectionMultiplexer.Connect(redisConfig);
        });

        services.AddScoped<IRedisStreamProducer, RedisStreamProducer>();
        services.AddCors(options =>
        {
            options.AddPolicy("Frontend", policy =>
            {
                policy
                    .WithOrigins(
                        "http://localhost:3000",
                        "http://127.0.0.1:3000",
                        "https://localhost:3000",
                        "https://127.0.0.1:3000",
                        "http://localhost:5000",
                        "http://127.0.0.1:5000"
                    )
                    .SetIsOriginAllowed(origin =>
                    {
                        if (string.IsNullOrWhiteSpace(origin)) return false;
                        if (Uri.TryCreate(origin, UriKind.Absolute, out var uri))
                        {
                            return uri.Host is "localhost" or "127.0.0.1";
                        }
                        return false;
                    })
                    .AllowAnyHeader()
                    .AllowAnyMethod()
                    .AllowCredentials();
            });
        });

        services.Configure<MemoryHealthCheckOptions>(options =>
        {
            options.ThresholdMB = 1024;
            options.DegradedThresholdMB = 512;
        });

        services.AddHealthChecks()
            .AddCheck<DatabaseHealthCheck>(
                "database",
                failureStatus: HealthStatus.Unhealthy,
                tags: ["db", "postgresql", "ready"])
            .AddCheck<MemoryHealthCheck>(
                "memory",
                failureStatus: HealthStatus.Degraded,
                tags: ["system", "memory"])
            .AddCheck<VectorIndexHealthCheck>(
                "vector-index-api",
                failureStatus: HealthStatus.Degraded,
                tags: ["external", "vector", "ai"])
            .AddCheck<QdrantHealthCheck>(
                "qdrant",
                failureStatus: HealthStatus.Degraded,
                tags: ["external", "vector", "database"])
            .AddCheck<RedisHealthCheck>(
                "redis",
                failureStatus: HealthStatus.Degraded,
                tags: ["external", "cache", "ready"]);

        services.AddHostedService<PostCleanupService>();
        services.AddHostedService<StoryExpirationService>();
        services.AddHostedService<OutboxProcessor>();
        services.AddHostedService<InboxProcessor>();
        services.AddHostedService<PostAIProcessingWorker>();

        var signalRRedisConnectionString = configuration["Redis:ConnectionString"] ?? "redis:6379";
        services.AddSignalR()
            .AddStackExchangeRedis(signalRRedisConnectionString, options =>
            {
                options.Configuration.ChannelPrefix = RedisChannel.Literal("favi:signalr");
                options.Configuration.AbortOnConnectFail = false;
            });

        services.Configure<VectorIndexOptions>(configuration.GetSection("VectorIndex"));
        services.AddHttpClient<IVectorIndexService, VectorIndexService>(client =>
        {
            var vectorConfig = configuration.GetSection("VectorIndex");
            var baseUrl = vectorConfig["BaseUrl"] ?? "http://vector-index-api:8080";
            var timeoutSeconds = int.Parse(vectorConfig["TimeoutSeconds"] ?? "60");
            client.BaseAddress = new Uri(baseUrl);
            client.Timeout = TimeSpan.FromSeconds(Math.Max(timeoutSeconds * 3, 300));
            client.DefaultRequestHeaders.Add("Accept", "application/json");
            client.DefaultRequestHeaders.Add("X-Internal-Service", "favi-backend");
        });

        services.Configure<NSFWOptions>(configuration.GetSection("NSFW"));
        services.AddHttpClient<INSFWService, NSFWService>(client =>
        {
            var nsfwConfig = configuration.GetSection("NSFW");
            var baseUrl = nsfwConfig["BaseUrl"] ?? "http://vector-index-api:8080";
            var timeoutSeconds = int.Parse(nsfwConfig["TimeoutSeconds"] ?? "30");
            client.BaseAddress = new Uri(baseUrl);
            client.Timeout = TimeSpan.FromSeconds(timeoutSeconds);
            client.DefaultRequestHeaders.Add("Accept", "application/json");
            client.DefaultRequestHeaders.Add("X-Internal-Service", "favi-backend");
        });

        services.AddDbContext<AppDbContext>(options =>
        {
            options.UseNpgsql(configuration.GetConnectionString("Default"), npgsqlOptions =>
            {
                npgsqlOptions.EnableRetryOnFailure(
                    maxRetryCount: 5,
                    maxRetryDelay: TimeSpan.FromSeconds(30),
                    errorCodesToAdd: null
                );
            });

            options.ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.PendingModelChangesWarning));
            options.EnableSensitiveDataLogging(environment.IsDevelopment());
            options.EnableDetailedErrors(environment.IsDevelopment());
        });

        return services;
    }
}
