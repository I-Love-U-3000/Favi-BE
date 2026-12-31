using Favi_BE.API.Hubs;
using Favi_BE.Data;
using Favi_BE.Modules.Messaging.Application.Contracts;
using Favi_BE.Modules.Messaging.Application.Contracts.ReadModels;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace Favi_BE.API.Application.Messaging;

internal sealed class ChatRealtimeGatewayAdapter : IChatRealtimeGateway
{
    private readonly IHubContext<ChatHub> _hub;
    private readonly AppDbContext _db;

    public ChatRealtimeGatewayAdapter(IHubContext<ChatHub> hub, AppDbContext db)
    {
        _hub = hub;
        _db = db;
    }

    public async Task NotifyMessageSentAsync(Guid conversationId, MessageReadModel message, CancellationToken ct = default)
    {
        var memberIds = await _db.UserConversations
            .AsNoTracking()
            .Where(uc => uc.ConversationId == conversationId)
            .Select(uc => uc.ProfileId.ToString())
            .ToListAsync(ct);

        if (memberIds.Count > 0)
        {
            await _hub.Clients.Users(memberIds).SendAsync("ReceiveMessage", message, ct);
        }
        else
        {
            await _hub.Clients.Group(conversationId.ToString()).SendAsync("ReceiveMessage", message, ct);
        }
    }

    public Task NotifyMessageReadAsync(Guid conversationId, Guid userId, Guid messageId, CancellationToken ct = default)
        => _hub.Clients.Group(conversationId.ToString())
            .SendAsync("MessageRead", new { conversationId, userId, messageId }, ct);
}
