using System.Reflection;
using Favi_BE.BuildingBlocks.Application.Data;
using Favi_BE.BuildingBlocks.Application.Inbox;
using Favi_BE.BuildingBlocks.Infrastructure.Inbox;
using Favi_BE.BuildingBlocks.Infrastructure.Outbox;
using Favi_BE.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Favi_BE.UnitTests;

public sealed class OutboxFanOutTests
{
    private sealed class Consumer(string name, IInbox inbox, Dictionary<string, int> calls,
        Func<bool> fail) : IInboxConsumer
    {
        public string MessageType => "reaction";
        public async Task HandleAsync(string id, string payload, CancellationToken ct = default)
        {
            if (!await inbox.TryStartProcessingAsync(id, name, MessageType, payload, ct)) return;
            if (fail()) throw new InvalidOperationException("retry");
            calls[name] = calls.GetValueOrDefault(name) + 1;
            await inbox.MarkProcessedAsync(id, name, ct);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DispatchesBothConsumers_AndRetryDoesNotRepeatSuccessfulConsumer(bool failure)
    {
        var services = new ServiceCollection();
        var database = Guid.NewGuid().ToString();
        var calls = new Dictionary<string, int>();
        services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(database));
        services.AddScoped<IBuildingBlocksDbContext>(sp => sp.GetRequiredService<AppDbContext>());
        services.AddScoped<IInbox, EfCoreInbox>();
        services.AddScoped<IInboxConsumer>(sp => new Consumer("first", sp.GetRequiredService<IInbox>(), calls, () => failure));
        services.AddScoped<IInboxConsumer>(sp => new Consumer("second", sp.GetRequiredService<IInbox>(), calls, () => false));
        await using var provider = services.BuildServiceProvider();
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.OutboxMessages.Add(new OutboxMessage { Id = Guid.NewGuid(), Type = "reaction", Payload = "{}" });
            await db.SaveChangesAsync();
        }
        var processor = new OutboxProcessor(provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<OutboxProcessor>.Instance);
        var process = typeof(OutboxProcessor).GetMethod("ProcessBatchAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)process.Invoke(processor, [CancellationToken.None])!;
        Assert.Equal(1, calls["second"]);
        if (failure)
        {
            Assert.False(calls.ContainsKey("first"));
            failure = false;
            await (Task)process.Invoke(processor, [CancellationToken.None])!;
        }
        Assert.Equal(1, calls["first"]);
        Assert.Equal(1, calls["second"]);
        await using var verify = provider.CreateAsyncScope();
        var context = verify.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(OutboxMessageStatus.Processed, (await context.OutboxMessages.SingleAsync()).Status);
        Assert.Equal(2, await context.InboxMessages.CountAsync(x => x.Status == InboxMessageStatus.Processed));
    }
}
