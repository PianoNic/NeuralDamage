using Mediator;
using Microsoft.EntityFrameworkCore;
using NeuralDamage.Infrastructure;
using NeuralDamage.Infrastructure.Models;

namespace NeuralDamage.Application.Commands;

/// <summary>The person has the chat open: everything in it so far is read.</summary>
public record MarkChatReadCommand(Guid ChatId, Guid UserId) : ICommand<Result>;

public class MarkChatReadHandler(NeuralDamageDbContext db) : ICommandHandler<MarkChatReadCommand, Result>
{
    public async ValueTask<Result> Handle(MarkChatReadCommand request, CancellationToken cancellationToken)
    {
        var member = await db.ChatMembers.FirstOrDefaultAsync(cm => cm.ChatId == request.ChatId && cm.UserId == request.UserId, cancellationToken);
        if (member is null)
            return Result.Failure("Not a member of this chat.");
        member.LastReadAt = DateTime.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}
