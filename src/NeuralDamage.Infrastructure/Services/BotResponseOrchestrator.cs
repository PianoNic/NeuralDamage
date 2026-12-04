using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NeuralDamage.Infrastructure.Dtos;
using NeuralDamage.Infrastructure.Services;
using NeuralDamage.Infrastructure.Services.BotDecision;
using NeuralDamage.Infrastructure.Services.Attachments;
using NeuralDamage.Infrastructure.Services.Memory;
using NeuralDamage.Infrastructure.Services.Stickers;
using NeuralDamage.Infrastructure.Mappers;
using NeuralDamage.Domain;

namespace NeuralDamage.Infrastructure.Services;

public class BotResponseOrchestrator(
    IServiceScopeFactory scopeFactory,
    IChatBotState botState,
    ILogger<BotResponseOrchestrator> logger,
    IOptions<BotBehaviorOptions>? options = null,
    BotClock? clock = null,
    IOptions<HistoryOptions>? history = null,
    IOptions<MemoryOptions>? memory = null) : IBotResponseOrchestrator
{
    private readonly MemoryOptions _memory = memory?.Value ?? new();
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _activeTasks = new();

    /// <summary>
    /// One bot posts in a chat at a time: bots answering the same message write side by side, but
    /// a reply split into parts goes out whole, so another bot's message never lands in the middle of it.
    /// </summary>
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _posting = new();
    private readonly BotBehaviorOptions _options = options?.Value ?? new();
    private readonly HistoryOptions _history = history?.Value ?? new();
    private readonly BotClock _clock = clock ?? BotClock.Default;

    public async Task ProcessMessageAsync(Guid chatId, Guid messageId, int depth = 0, CancellationToken ct = default)
    {
        CancelPendingResponses(chatId);

        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _activeTasks[chatId] = cts;
        var reactions = Task.CompletedTask;
        var typingShown = false;

        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<NeuralDamageDbContext>();
            var decisionEngine = scope.ServiceProvider.GetRequiredService<IBotDecisionEngine>();
            var openRouter = scope.ServiceProvider.GetRequiredService<IOpenRouterService>();
            var notifications = scope.ServiceProvider.GetRequiredService<IChatNotificationService>();

            // Text-only bots and Jev read a picture through its description,
            // which was started on upload and is usually done by now.
            await WaitForDescriptionsAsync(scope.ServiceProvider, db, messageId, cts.Token);

            // ReplyTo is what Jev reads as "this answers Rex", and what the
            // fallback uses to pick the bot replied to.
            var message = await db.Messages
                .Include(m => m.SenderUser)
                .Include(m => m.SenderBot)
                .Include(m => m.ReplyTo!).ThenInclude(r => r.SenderUser)
                .Include(m => m.ReplyTo!).ThenInclude(r => r.SenderBot)
                .Include(m => m.Attachments)
                .Include(m => m.Sticker)
                .AsNoTracking()
                .FirstOrDefaultAsync(m => m.Id == messageId, cts.Token);

            if (message is null || message.Content.StartsWith('/')) return;

            // A person spoke since this bot message was queued: the bots answer
            // them instead of carrying on among themselves.
            if (depth > 0 && await db.Messages.AnyAsync(m => m.ChatId == chatId && m.SenderUserId != null && m.CreatedAt > message.CreatedAt, cts.Token))
                return;

            // The only things applied before Jev are the user's own commands -
            // /mute and /stop - and that a bot never answers itself.
            var bots = await db.ChatMembers
                .Where(cm => cm.ChatId == chatId && cm.BotId != null && cm.Bot!.IsActive)
                .Select(cm => cm.Bot!)
                .AsNoTracking()
                .ToListAsync(cts.Token);
            bots = bots.Where(b => b.Id != message.SenderBotId && !botState.IsMuted(chatId, b.Id) && !botState.IsStopped(chatId)).ToList();
            if (bots.Count == 0) return;

            // Everything the replies read is as it stands now: a bot answers
            // this message, not what the others are about to say about it.
            var roundStart = message.CreatedAt > DateTime.UtcNow ? message.CreatedAt : DateTime.UtcNow;

            var decided = await decisionEngine.DecideAsync(chatId, message, bots, cts.Token);

            // Reactions land on their own timing, alongside the replies; a
            // replying bot may react too.
            reactions = Task.WhenAll(decided
                .Where(d => d.Reacts)
                .Select(d => ReactAsync(chatId, message.Id, d.Bot, d.Emoji!, cts.Token)));

            var replying = decided.Where(d => d.Action == BotAction.Reply).ToList();
            var responders = replying.Select(d => d.Bot).ToList();
            if (responders.Count > 0)
                responders = await DropBrokenModelsAsync(scope.ServiceProvider, openRouter, notifications, chatId, responders, cts.Token);
            if (responders.Count == 0) return;
            var stickerOnly = replying.Where(d => d.StickerOnly).Select(d => d.Bot.Id).ToHashSet();

            // Sorted: the database gives no order, and the names are part of
            // the system prompt, which has to read the same on every call.
            var members = await db.ChatMembers
                .Where(cm => cm.ChatId == chatId)
                .Include(cm => cm.User)
                .Include(cm => cm.Bot)
                .AsNoTracking()
                .ToListAsync(cts.Token);
            // People with nicknames are listed with them, so a bot that knows "Niclas" mentions "@Niclas" and it reaches PianoNic.
            var participantNames = members.Select(m => m.User is { } user ? PeopleNames.ForPrompt(user) : m.Bot?.Name ?? "Unknown").Order(StringComparer.Ordinal).ToList();
            var chat = await db.Chats.AsNoTracking().FirstOrDefaultAsync(c => c.Id == chatId, cts.Token);
            var chatName = chat?.Name;
            var canSee = await VisionModelsAsync(openRouter, cts.Token);
            var stickers = await StickerCatalog.LoadAsync(db, cts.Token);
            var round = new Round(chatId, message, roundStart, participantNames, chatName, stickers, chat);

            // Every replying bot starts at once, each with its own read delay,
            // typing, generation and post. Each works in a scope of its own:
            // an EF context is not safe to share between them.
            typingShown = true;
            var replies = await Task.WhenAll(responders.Select(bot => ReplyAsync(round, bot, canSee.Contains(bot.ModelId), stickerOnly.Contains(bot.Id), cts.Token)));

            // Each reply is a new message and gets its own single Jev call,
            // which is how bots answer each other - up to the hop limit.
            // A bot's window dropped a chunk: fold it into the summary, in the
            // background, so the round never waits on it.
            if (round.CompactBefore is { } before)
                _ = scope.ServiceProvider.GetService<IChatCompactor>()?.Schedule(chatId, before);

            // Only the newest reply carries the conversation on: queuing every
            // one let each start a thread of its own, and the bots fanned out.
            var chained = replies.Where(r => r.Count > 0).Select(r => r[^1]).OrderBy(m => m.CreatedAt).TakeLast(1).ToList();
            await ChainAsync(scope.ServiceProvider, chatId, chained, depth + 1, cts.Token);
        }
        catch (OperationCanceledException)
        {
            logger.LogInformation("Bot response processing cancelled for chat {ChatId}", chatId);
            if (typingShown)
                await NotifyCancelledAsync(chatId);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error processing bot responses for chat {ChatId}", chatId);
        }
        finally
        {
            // Reactions share the round's token, so it must outlive them.
            await reactions;

            // Only remove our own entry: a newer round may already have replaced it.
            _activeTasks.TryRemove(new KeyValuePair<Guid, CancellationTokenSource>(chatId, cts));
            cts.Dispose();
        }
    }

    /// <summary>What every bot replying to one message shares.</summary>
    private sealed record Round(Guid ChatId, Message Message, DateTime Start, List<string> ParticipantNames, string? ChatName, StickerCatalog Stickers, Chat? Chat)
    {
        private readonly Lock _gate = new();

        /// <summary>The latest start of a window that dropped messages this round; everything before it gets summarised.</summary>
        public DateTime? CompactBefore { get; private set; }

        public void Compact(DateTime before)
        {
            lock (_gate)
                if (CompactBefore is null || before > CompactBefore)
                    CompactBefore = before;
        }
    }

    /// <summary>
    /// One bot's reply, in its own scope: read, type, generate, post. A failure
    /// is this bot's alone; only cancellation ends the others too.
    /// </summary>
    private async Task<List<Message>> ReplyAsync(Round round, Bot bot, bool canSee, bool stickerOnly, CancellationToken ct)
    {
        try
        {
            // Read the message, then a moment to think: longer before answering
            // a bot, since nobody fires back within a second.
            var pause = round.Message.SenderBotId is null
                ? BotBehaviorOptions.Between(_options.ReadDelayMin, _options.ReadDelayMax)
                : BotBehaviorOptions.Between(_options.BotTurnDelayMin, _options.BotTurnDelayMax);
            await Task.Delay(_options.ReadingTime(round.Message.Content.Length) + pause, ct);

            using var scope = scopeFactory.CreateScope();
            var services = scope.ServiceProvider;
            var sent = await RespondAsync(
                services.GetRequiredService<NeuralDamageDbContext>(),
                services.GetRequiredService<IOpenRouterService>(),
                services.GetRequiredService<IChatNotificationService>(),
                round, bot, canSee ? services.GetService<IAttachmentStorage>() : null, stickerOnly, ct);
            // Every few of its messages, the bot's memory reads the chat, in the background.
            if (sent.Count > 0)
                _ = services.GetService<IMemoryExtractor>()?.BotSpoke(round.ChatId, bot.Id);
            return sent;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Bot {BotName} failed to reply in chat {ChatId}", bot.Name, round.ChatId);
            return [];
        }
    }

    /// <summary>
    /// Leaves out responders whose model is gone from OpenRouter or refused by
    /// the policy: asking would only fail. The chat is told once per bot, not
    /// on every message, until the bot's model is changed.
    /// </summary>
    private async Task<List<Bot>> DropBrokenModelsAsync(IServiceProvider services, IOpenRouterService openRouter, IChatNotificationService notifications, Guid chatId, List<Bot> responders, CancellationToken ct)
    {
        var lookup = await services.GetRequiredService<ModelPolicy>().StatusLookupAsync(openRouter, ct);
        var working = new List<Bot>();
        foreach (var bot in responders)
        {
            var status = lookup(bot.ModelId);
            if (status.IsAvailable)
            {
                working.Add(bot);
                continue;
            }

            if (!botState.TryMarkModelNotice(chatId, bot.Id))
                continue;
            logger.LogInformation("Bot {BotName} skipped in chat {ChatId}: {Reason}", bot.Name, chatId, status.Reason);
            await notifications.NotifySystemMessage(chatId, $"{bot.Name}'s model {CustomProvider.NameOf(services.GetService<IConfiguration>(), bot.ModelId)} is no longer available. Edit the bot to pick another.");
        }
        return working;
    }

    /// <summary>
    /// Queues each reply of the round as a message of its own, so every one
    /// gets its own Jev call - until the chain is
    /// <see cref="BotBehaviorOptions.MaxBotChainDepth"/> hops long. A reply
    /// split into parts is queued by its last part; Jev reads the rest as the
    /// messages before it.
    /// </summary>
    private async Task ChainAsync(IServiceProvider services, Guid chatId, List<Message> replies, int depth, CancellationToken ct)
    {
        if (replies.Count == 0 || depth > _options.MaxBotChainDepth)
            return;

        var queue = services.GetService<IBotResponseQueue>();
        if (queue is null)
            return;

        foreach (var reply in replies)
            await queue.EnqueueAsync(chatId, reply.Id, depth, ct);
    }

    /// <summary>
    /// One bot's turn: generate while showing it typing, then post the reply -
    /// split into a few messages if it has separate thoughts - paced like
    /// someone typing it. Returns the messages it posted.
    /// </summary>
    private async Task<List<Message>> RespondAsync(
        NeuralDamageDbContext db,
        IOpenRouterService openRouter,
        IChatNotificationService notifications,
        Round round,
        Bot bot,
        IAttachmentStorage? images,
        bool stickerOnly,
        CancellationToken ct)
    {
        var (chatId, message) = (round.ChatId, round.Message);
        using var typingCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // A sticker is one tap: nobody sees the bot typing for it.
        var typing = stickerOnly ? Task.CompletedTask : KeepTypingAsync(notifications, chatId, bot, typingCts.Token);
        var sinceTypingStarted = Stopwatch.StartNew();

        try
        {
            // The history as it stood when the round started: the bots reply
            // side by side, not to each other. It starts where this bot's last
            // history started, so the prompt begins the same way and hits the
            // provider's cache; the window only moves on once it outgrows the
            // budget.
            var budget = HistoryBudget.For(await ContextLengthAsync(openRouter, bot, ct), _history);
            var query = db.Messages.Where(m => m.ChatId == chatId && m.CreatedAt <= round.Start);
            // A bot with no history start yet (a restart, or /compact just
            // folded the chat) starts where the summary ends, so nothing is
            // both summarised and sent. Once set, the start only moves when
            // its own window does, and another bot's compaction leaves it be.
            var historyStart = botState.HistoryStart(chatId, bot.Id);
            var since = historyStart ?? await db.Chats.Where(c => c.Id == chatId).Select(c => c.SummarizedBefore).FirstOrDefaultAsync(ct);
            if (since is { } from)
                query = query.Where(m => m.CreatedAt >= from);
            var recentMessages = await query
                .OrderByDescending(m => m.CreatedAt)
                .Take(budget.Messages * 2)
                .Include(m => m.SenderUser)
                .Include(m => m.SenderBot)
                .Include(m => m.Attachments)
                .Include(m => m.Sticker)
                .Include(m => m.ReplyTo!).ThenInclude(r => r.SenderUser)
                .Include(m => m.ReplyTo!).ThenInclude(r => r.SenderBot)
                .ToListAsync(ct);
            recentMessages.Reverse();

            var window = BotPromptBuilder.TrimHistory(recentMessages, message.Id, budget);
            if (window.Count > 0)
            {
                botState.SetHistoryStart(chatId, bot.Id, window[0].CreatedAt);
                if (window.Count < recentMessages.Count)
                    round.Compact(window[0].CreatedAt);
            }

            var summary = await SummaryAsync(db, chatId, bot.Id, window.Count > 0 ? window[0].CreatedAt : null, historyStart, ct);
            var canTextDirectly = round.Chat is { } here && BotDirectMessages.CanSendFrom(bot, here, _options);
            var systemPrompt = BotPromptBuilder.WithStickers(BotPromptBuilder.BuildSystemPrompt(bot, round.ParticipantNames, round.ChatName, canTextDirectly), round.Stickers.ForPrompt);
            var pictures = images is null ? null : await LoadImagesAsync(images, window, message.Id, ct);
            var history = BotPromptBuilder.BuildHistory(window, bot.Id, message.Id, pictures, summary, budget);

            var language = ChatLanguage.OfPeople(recentMessages);
            // What the bot remembers, matched to the last few messages. A note rather than part of
            // the system prompt, which stays the same from one message to the next for the cache.
            var said = string.Join(" ", window.TakeLast(4).Select(m => m.Content));
            var recalled = await BotMemories.RecallForChatAsync(db, bot, chatId, said, _memory, ct);
            List<ChatMessage> remembered = BotMemories.Note(recalled) is { } note ? [new ChatMessage("user", note)] : [];
            var instruction = stickerOnly ? BotPromptBuilder.StickerOnly(round.Stickers.Suggestions()) : BotPromptBuilder.WithStickerHint(BotPromptBuilder.ChatLength, round.Stickers.Suggestions());
            var responseText = await GenerateAsync(openRouter, bot, systemPrompt, [.. history, .. remembered, BotPromptBuilder.BuildNote(instruction: instruction, clock: _clock, bot: bot, language: language)], ct);
            if (string.IsNullOrWhiteSpace(responseText))
            {
                // Both attempts failed or came back empty: say so rather than
                // leave the room waiting on a bot that is never going to answer.
                await notifications.NotifySystemMessage(chatId, $"{bot.Name} failed to respond.");
                return [];
            }

            // Saying the same thing twice is the quickest way to sound like a
            // bot, so a near-repeat of a recent message gets one more try, and
            // is dropped if the model repeats itself again. The check runs on
            // what would actually be posted, and against whole earlier replies
            // as well as their parts: a reply split into a few messages is
            // never a near-duplicate of any one of them on its own.
            var ownRecent = OwnRecentReplies(recentMessages, bot.Id);
            // A text the bot decided to send someone directly leaves the reply here and goes to their direct chat.
            var (forChat, textDirectly) = BotDirectMessages.Extract(responseText);
            var parts = forChat.Length == 0 ? [] : ToParts(forChat, bot.Name, round.Stickers);
            // The same sticker twice in a few messages reads like a bot on repeat.
            var recentStickers = recentMessages.TakeLast(10).Where(m => m.StickerId != null).Select(m => m.StickerId!.Value).ToHashSet();
            parts = parts.Where(p => p.Sticker is null || !recentStickers.Contains(p.Sticker.Id)).ToList();
            // Jev picked a sticker for this bot: words would be one more reply in the crowd.
            if (stickerOnly)
                parts = parts.Where(p => p.Sticker is not null).Take(1).ToList();
            if (parts.Count == 0 && stickerOnly)
            {
                logger.LogInformation("Bot {BotName} was to send a sticker but named none the library has; dropping it", bot.Name);
                return [];
            }
            if (parts.Count == 0 && textDirectly is not null)
            {
                await typingCts.CancelAsync();
                await TextDirectlyAsync(db, notifications, bot, round, textDirectly, ct);
                return [];
            }
            if (parts.Count == 0)
            {
                // Only a stage direction or punctuation: nothing worth posting.
                logger.LogInformation("Bot {BotName} replied with filler only; dropping it", bot.Name);
                return [];
            }
            if (Repeats(parts, ownRecent))
            {
                logger.LogInformation("Bot {BotName} repeated itself; regenerating once", bot.Name);
                var retry = await GenerateAsync(openRouter, bot, systemPrompt,
                    [.. history, BotPromptBuilder.BuildNote(instruction: $"You were about to say \"{responseText}\", which repeats something you already said. Say something different. {BotPromptBuilder.ChatLength}", clock: _clock, bot: bot, language: language)],
                    ct);
                (forChat, textDirectly) = BotDirectMessages.Extract(retry ?? "");
                parts = string.IsNullOrWhiteSpace(forChat) ? [] : ToParts(forChat, bot.Name, round.Stickers);
                if (parts.Count == 0 || Repeats(parts, ownRecent))
                {
                    logger.LogInformation("Bot {BotName} repeated itself again; dropping the reply", bot.Name);
                    return [];
                }
            }

            var sent = new List<Message>();
            var gate = _posting.GetOrAdd(chatId, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(ct);
            try
            {
                for (var i = 0; i < parts.Count; i++)
                {
                    // Keep typing for about as long as a person would need for this
                    // part. Generating the first one already took a while, and that
                    // counts: a slow model does not then also type slowly.
                    // A sticker goes out at once, being a tap rather than typing.
                    var remaining = parts[i].Sticker is not null ? TimeSpan.Zero
                        : _options.TypingTime(parts[i].Text.Length) - (i == 0 ? sinceTypingStarted.Elapsed : TimeSpan.Zero);
                    if (remaining > TimeSpan.Zero)
                        await Task.Delay(remaining, ct);

                    // Stop the indicator before the last part lands, so a late
                    // heartbeat cannot bring it back after the message.
                    if (i == parts.Count - 1)
                    {
                        await typingCts.CancelAsync();
                        await typing;
                    }

                    // Only the first part carries the reply link; the rest read as
                    // the same person carrying on.
                    var botMessage = new Message
                    {
                        ChatId = chatId,
                        SenderBotId = bot.Id,
                        Content = parts[i].Text,
                        StickerId = parts[i].Sticker?.Id,
                        ReplyToId = i == 0 ? message.Id : null
                    };
                    db.Messages.Add(botMessage);
                    if (parts[i].Sticker is { } sticker && await db.Stickers.FirstOrDefaultAsync(s => s.Id == sticker.Id, ct) is { } used)
                        used.UseCount++;
                    await db.SaveChangesAsync(ct);
                    sent.Add(botMessage);

                    // Broadcast
                    var loaded = await db.Messages
                        .Include(m => m.SenderBot)
                        .Include(m => m.Sticker)
                        .Include(m => m.Reactions).ThenInclude(r => r.User)
                        .Include(m => m.Reactions).ThenInclude(r => r.Bot)
                        .Include(m => m.ReplyTo!).ThenInclude(r => r.SenderUser)
                        .Include(m => m.ReplyTo!).ThenInclude(r => r.SenderBot)
                        .AsNoTracking()
                        .FirstAsync(m => m.Id == botMessage.Id, ct);
                    await notifications.NotifyMessageNew(chatId, loaded.ToDto());
                }
            }
            finally
            {
                gate.Release();
            }

            if (textDirectly is not null)
                await TextDirectlyAsync(db, notifications, bot, round, textDirectly, ct);
            return sent;
        }
        finally
        {
            await typingCts.CancelAsync();
            await typing;
        }
    }

    /// <summary>Sends the bot's direct text when it may; a refused one is only logged, the chat never hears of it.</summary>
    private async Task TextDirectlyAsync(NeuralDamageDbContext db, IChatNotificationService notifications, Bot bot, Round round, DirectMessageAsk ask, CancellationToken ct)
    {
        if (round.Chat is not { } chat)
            return;
        try
        {
            var sent = await BotDirectMessages.SendAsync(db, notifications, bot, chat, ask, _options, DateTime.UtcNow, ct);
            if (sent is null)
                logger.LogInformation("Bot {BotName} wanted to text {To} directly from chat {ChatId}, but may not", bot.Name, ask.To, chat.Id);
            else
                logger.LogInformation("Bot {BotName} texted {To} directly from chat {ChatId}", bot.Name, ask.To, chat.Id);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Bot {BotName} failed to text {To} directly", bot.Name, ask.To);
        }
    }

    /// <summary>The model's context, or null (the smallest budget) when it cannot be told.</summary>
    private async Task<int?> ContextLengthAsync(IOpenRouterService openRouter, Bot bot, CancellationToken ct)
    {
        try
        {
            return await openRouter.ContextLengthAsync(bot.ModelId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Context of {ModelId} unknown; {BotName} gets the smallest history", bot.ModelId, bot.Name);
            return null;
        }
    }

    /// <summary>
    /// The chat summary this bot's history starts with. It is the one the bot
    /// saw last time, so the start of its prompt stays the same and keeps
    /// hitting the cache, and is read again only when that one is stale: the
    /// bot's window moved, or the summary it has does not reach the window yet
    /// and a newer one does. So after a chunk drops the bot takes up the new
    /// summary once it is written, and another bot's compaction leaves it be.
    /// </summary>
    private async Task<string?> SummaryAsync(NeuralDamageDbContext db, Guid chatId, Guid botId, DateTime? windowStart, DateTime? previousStart, CancellationToken ct)
    {
        var seen = botState.HistorySummary(chatId, botId);
        if (seen is not null && windowStart == previousStart && seen.Before >= windowStart)
            return seen.Text;

        var stored = await db.Chats.Where(c => c.Id == chatId)
            .Select(c => new SummarySeen(c.Summary, c.SummarizedBefore))
            .FirstOrDefaultAsync(ct) ?? new SummarySeen(null, null);
        if (seen is null || windowStart != previousStart || stored.Before != seen.Before)
        {
            seen = stored;
            botState.SetHistorySummary(chatId, botId, seen);
        }
        return seen.Text;
    }

    /// <summary>
    /// Waits, for at most <see cref="AttachmentOptions.DescriptionWait"/>, for
    /// the describer to finish the trigger message's images. Past that the
    /// round goes on and text-only bots see a bare "[image from alice]".
    /// </summary>
    private static async Task WaitForDescriptionsAsync(IServiceProvider services, NeuralDamageDbContext db, Guid messageId, CancellationToken ct)
    {
        if (services.GetService<IImageDescriber>() is not { } describer)
            return;
        var pending = await db.Attachments
            .Where(a => a.MessageId == messageId && a.Description == null)
            .Select(a => a.Id)
            .ToListAsync(ct);
        if (pending.Count == 0)
            return;
        var wait = (services.GetService<AttachmentOptions>() ?? new AttachmentOptions()).DescriptionWait;
        await describer.WaitAsync(pending, wait, ct);
    }

    /// <summary>
    /// The ids of the models that can see images, from the catalogue. When it
    /// cannot be read every bot is treated as text-only, which always works.
    /// </summary>
    private async Task<IReadOnlySet<string>> VisionModelsAsync(IOpenRouterService openRouter, CancellationToken ct)
    {
        try
        {
            var models = await openRouter.ListModelsAsync(ct);
            return (models ?? []).Where(m => m.Capabilities.Contains(ModelMetadata.Vision)).Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Model catalogue unavailable; every bot gets image descriptions instead of images");
            return new HashSet<string>();
        }
    }

    /// <summary>
    /// The pictures a vision model gets as images: only those on the message
    /// being answered. Every older one goes in as its description, so the
    /// history before that message is text only. Some providers stop caching
    /// a prompt altogether once it holds an image, and an image resent on
    /// every turn would keep the whole history out of their cache.
    /// </summary>
    private static async Task<Dictionary<Guid, ImagePart>> LoadImagesAsync(IAttachmentStorage storage, List<Message> window, Guid answeringId, CancellationToken ct)
    {
        var images = new Dictionary<Guid, ImagePart>();
        foreach (var attachment in window.Where(m => m.Id == answeringId && !m.IsStoryReply).SelectMany(m => m.Attachments))
            if (await storage.ReadAllAsync(attachment.ChatId, attachment.Id, ct) is { } data)
                images[attachment.Id] = new ImagePart(attachment.ContentType, data);
        return images;
    }

    /// <summary>
    /// Generates a reply, or returns empty when the model gives nothing usable.
    /// </summary>
    private Task<string> GenerateAsync(IOpenRouterService openRouter, Bot bot, string systemPrompt, List<ChatMessage> history, CancellationToken ct) =>
        GenerateAsync(openRouter, bot.Name, bot.ModelId, bot.Temperature, systemPrompt, history, logger, ct);

    /// <summary>
    /// A model's answer in two tries, the second one cooler, or empty when
    /// neither gave anything usable. Shared by chat replies and the feed.
    /// </summary>
    public static async Task<string> GenerateAsync(IOpenRouterService openRouter, string botName, string modelId, double temperature, string systemPrompt, List<ChatMessage> history, ILogger logger, CancellationToken ct)
    {
        var bot = new { Name = botName, ModelId = modelId, Temperature = temperature };
        // Sampling is non-deterministic and a model run hot will occasionally
        // return nothing at all, so one empty result is worth a second attempt
        // before giving up - otherwise the bot just looks broken to the person
        // who asked.
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            // A model run hot can spiral: at temperature 2 one reasoning
            // model spent 2494 tokens thinking and returned nothing, or
            // returned garbage. Retrying at the same setting mostly
            // reproduces it, so the second attempt backs the temperature
            // off to a range these models stay coherent in.
            var attemptTemperature = attempt == 1
                ? bot.Temperature
                : Math.Min(bot.Temperature, 1.0);

            string responseText;
            try
            {
                responseText = await openRouter.GenerateResponseAsync(bot.ModelId, attemptTemperature, systemPrompt, history, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Failed to generate response for bot {BotName}", bot.Name);
                return string.Empty;
            }

            if (!string.IsNullOrWhiteSpace(responseText))
                return responseText;

            logger.LogWarning(
                "Bot {BotName} returned an empty response for model {ModelId} at temperature {Temperature} (attempt {Attempt} of 2)",
                bot.Name, bot.ModelId, attemptTemperature, attempt);
        }

        return string.Empty;
    }

    /// <summary>
    /// Shows the bot typing until <paramref name="ct"/> is cancelled. The event
    /// is re-sent on a heartbeat, because the client expires an indicator a few
    /// seconds after the last one - a fixed timer lost it on slow models.
    /// </summary>
    private async Task KeepTypingAsync(IChatNotificationService notifications, Guid chatId, Bot bot, CancellationToken ct)
    {
        try
        {
            do
            {
                await notifications.NotifyBotTyping(chatId, bot.Id, bot.Name);
                if (_options.TypingHeartbeat <= TimeSpan.Zero)
                    return;
                await Task.Delay(_options.TypingHeartbeat, ct);
            }
            while (!ct.IsCancellationRequested);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to send typing for bot {BotName}", bot.Name);
        }
    }

    /// <summary>Clears the typing indicators of a round that was cut short.</summary>
    private async Task NotifyCancelledAsync(Guid chatId)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            await scope.ServiceProvider.GetRequiredService<IChatNotificationService>().NotifyBotResponseCancelled(chatId);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to send response cancelled for chat {ChatId}", chatId);
        }
    }

    /// <summary>
    /// One bot's reaction, after a moment of its own. Runs in its own scope
    /// because it overlaps the replies, and never throws: a reaction that fails
    /// to land is not worth failing a round over.
    /// </summary>
    private async Task ReactAsync(Guid chatId, Guid messageId, Bot bot, string emoji, CancellationToken ct)
    {
        try
        {
            await Task.Delay(BotBehaviorOptions.Between(_options.ReactionDelayMin, _options.ReactionDelayMax), ct);

            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<NeuralDamageDbContext>();
            var notifications = scope.ServiceProvider.GetRequiredService<IChatNotificationService>();

            if (await db.Reactions.AnyAsync(r => r.MessageId == messageId && r.BotId == bot.Id && r.Emoji == emoji, ct))
                return;

            db.Reactions.Add(new Reaction { MessageId = messageId, BotId = bot.Id, Emoji = emoji });
            await db.SaveChangesAsync(ct);
            logger.LogInformation("Bot {BotName} reacted with {Emoji}", bot.Name, emoji);

            // The client replaces the message's whole reaction set.
            var reactions = await db.Reactions
                .Where(r => r.MessageId == messageId)
                .Include(r => r.User)
                .Include(r => r.Bot)
                .AsNoTracking()
                .ToListAsync(ct);

            await notifications.NotifyReactionUpdated(chatId, messageId, reactions.ToGroups());
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to add {BotName}'s reaction in chat {ChatId}", bot.Name, chatId);
        }
    }

    public void CancelPendingResponses(Guid chatId)
    {
        // Cancel only. The round that owns the source is still using its token
        // and disposes it in its own finally; disposing here made an ordinary
        // cancel surface as an ObjectDisposedException.
        if (!_activeTasks.TryRemove(chatId, out var cts))
            return;

        try { cts.Cancel(); }
        catch (ObjectDisposedException) { } // the round finished in between; nothing to cancel
    }

    /// <summary>
    /// Cleans a model's reply into the messages that would be posted: its own
    /// name prefix, any lines written for other people and any invented
    /// "[image from ...]" lines go, then it is split, each "[sticker: name]"
    /// becomes a sticker message (or nothing, for a name the library does not
    /// have), and parts that are only a stage direction or punctuation are dropped.
    /// </summary>
    private List<ReplyPart> ToParts(string reply, string botName, StickerCatalog stickers) =>
        BotReplyFormatter.ToParts(reply, botName, _options.MaxReplyParts, stickers.Find);

    /// <summary>Only the text counts: sending a sticker again is not saying the same thing twice.</summary>
    private static bool Repeats(List<ReplyPart> parts, List<string> ownRecent)
    {
        var texts = parts.Where(p => p.Sticker is null).Select(p => p.Text).ToList();
        return BotReplyFormatter.IsNearDuplicate(string.Join("\n", texts), ownRecent)
            || texts.Any(p => BotReplyFormatter.IsNearDuplicate(p, ownRecent));
    }

    /// <summary>
    /// The bot's last few messages, plus its last few replies put back
    /// together: a reply starts with the message that carries the reply link,
    /// and the parts after it carry on without one.
    /// </summary>
    private static List<string> OwnRecentReplies(IEnumerable<Message> chronological, Guid botId)
    {
        var own = chronological.Where(m => m.SenderBotId == botId).ToList();
        var replies = new List<List<string>>();
        foreach (var m in own)
        {
            if (m.ReplyToId is not null || replies.Count == 0)
                replies.Add([]);
            replies[^1].Add(m.Content);
        }

        return own.TakeLast(5).Select(m => m.Content)
            .Concat(replies.TakeLast(3).Where(r => r.Count > 1).Select(r => string.Join("\n", r)))
            .ToList();
    }
}
