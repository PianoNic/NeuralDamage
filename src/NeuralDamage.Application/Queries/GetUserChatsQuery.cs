using Mediator;
using Microsoft.EntityFrameworkCore;
using NeuralDamage.Infrastructure.Dtos;
using NeuralDamage.Infrastructure.Services;
using NeuralDamage.Infrastructure.Services.BotDecision;
using NeuralDamage.Infrastructure;
using NeuralDamage.Infrastructure.Mappers;
using NeuralDamage.Infrastructure.Models;

namespace NeuralDamage.Application.Queries;

public record GetUserChatsQuery(Guid UserId) : IQuery<Result<List<ChatDto>>>;

public class GetUserChatsHandler(NeuralDamageDbContext db) : IQueryHandler<GetUserChatsQuery, Result<List<ChatDto>>>
{
    /// <summary>The last message is cut to this for the inbox line.</summary>
    private const int PreviewLength = 120;

    /// <summary>Unread messages are counted up to this; the inbox shows "99+" past it.</summary>
    public const int MaxUnread = 100;

    public async ValueTask<Result<List<ChatDto>>> Handle(GetUserChatsQuery request, CancellationToken cancellationToken)
    {
        var rows = await db.ChatMembers
            .Where(cm => cm.UserId == request.UserId)
            .OrderByDescending(cm => cm.Chat.UpdatedAt)
            .Select(cm => new { c = cm.Chat, ReadAt = cm.LastReadAt ?? cm.JoinedAt })
            .Select(x => new
            {
                // What others wrote since the reader last had the chat open, their own never.
                Unread = x.c.Messages
                    .Where(m => m.CreatedAt > x.ReadAt && (m.SenderUserId == null || m.SenderUserId != request.UserId))
                    .Take(MaxUnread)
                    .Count(),
                x.c.Id,
                x.c.Name,
                x.c.CreatedById,
                x.c.CreatedAt,
                x.c.UpdatedAt,
                IsDirect = x.c.DirectKey != null,
                x.c.AvatarUrl,
                MemberCount = x.c.Members.Count,
                Last = x.c.Messages
                    .OrderByDescending(m => m.CreatedAt)
                    .Select(m => new
                    {
                        m.Content,
                        HasSticker = m.StickerId != null,
                        HasImage = m.Attachments.Any(),
                        Sender = m.SenderBot != null ? m.SenderBot.Name : m.SenderUser != null ? m.SenderUser.DisplayName : null,
                        Mine = m.SenderUserId == request.UserId,
                        m.CreatedAt,
                    })
                    .FirstOrDefault(),
                Members = x.c.Members
                    .Where(cm => cm.UserId != request.UserId)
                    .OrderBy(cm => cm.BotId == null)
                    .ThenBy(cm => cm.JoinedAt)
                    .Take(2)
                    .Select(cm => new ChatPreviewMemberDto(
                        cm.Bot != null ? cm.Bot.Name : cm.User!.DisplayName,
                        cm.Bot != null ? cm.Bot.AvatarUrl : cm.User!.AvatarUrl,
                        cm.Bot != null ? cm.Bot.ModelId : null,
                        cm.BotId != null))
                    .ToList(),
            })
            .ToListAsync(cancellationToken);

        var chats = rows
            .Select(r => new ChatDto(
                r.Id,
                r.Name,
                r.CreatedById,
                r.CreatedAt,
                r.UpdatedAt,
                r.IsDirect,
                new ChatPreviewDto(
                    r.Last is null ? null : PreviewOf(r.Last.Content, r.Last.HasSticker, r.Last.HasImage),
                    r.Last is null ? null : r.Last.Mine ? "You" : r.Last.Sender,
                    r.Last?.CreatedAt,
                    r.MemberCount,
                    r.Members,
                    r.Unread),
                r.AvatarUrl))
            .ToList();

        return Result<List<ChatDto>>.Success(chats);
    }

    private static string PreviewOf(string content, bool hasSticker, bool hasImage)
    {
        var text = content.ReplaceLineEndings(" ").Trim();
        if (text.Length == 0) return hasSticker ? "Sent a sticker" : hasImage ? "Sent a picture" : "";
        return text.Length <= PreviewLength ? text : text[..PreviewLength].TrimEnd() + "…";
    }
}
