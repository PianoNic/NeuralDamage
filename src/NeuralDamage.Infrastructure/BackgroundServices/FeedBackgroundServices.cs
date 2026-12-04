using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NeuralDamage.Domain;
using NeuralDamage.Infrastructure.Mappers;
using NeuralDamage.Infrastructure.Services;
using NeuralDamage.Infrastructure.Services.Memory;
using NeuralDamage.Infrastructure.Services.Music;
using NeuralDamage.Infrastructure.Dtos;
using NeuralDamage.Infrastructure.Services.Feed;
using NeuralDamage.Infrastructure.Services.Stories;
using NeuralDamage.Infrastructure.Services.Images;
using NeuralDamage.Infrastructure.Services.WebImages;

namespace NeuralDamage.Infrastructure.BackgroundServices;

/// <summary>What one scheduler tick made.</summary>
public record FeedTick(List<Post> Posts, List<StoryDto> Stories);

public class FeedQueue : IFeedQueue
{
    private readonly Channel<FeedEvent> _channel = Channel.CreateUnbounded<FeedEvent>();

    public ChannelReader<FeedEvent> Reader => _channel.Reader;

    public ValueTask EnqueueAsync(FeedEvent item, CancellationToken ct = default) => _channel.Writer.WriteAsync(item, ct);
}

/// <summary>
/// Hands each post's events to a worker of its own: within a thread they are
/// answered in order, across threads at the same time, as chats are.
/// </summary>
public class FeedBackgroundService(FeedQueue queue, FeedConversation conversation, ILogger<FeedBackgroundService> logger) : BackgroundService
{
    private readonly ConcurrentDictionary<Guid, Channel<FeedEvent>> _threads = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var item in queue.Reader.ReadAllAsync(stoppingToken))
        {
            var thread = _threads.GetOrAdd(item.PostId, postId =>
            {
                var channel = Channel.CreateUnbounded<FeedEvent>(new UnboundedChannelOptions { SingleReader = true });
                _ = Task.Run(() => RunAsync(channel.Reader, stoppingToken), stoppingToken);
                return channel;
            });
            thread.Writer.TryWrite(item);
        }
    }

    private async Task RunAsync(ChannelReader<FeedEvent> reader, CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var item in reader.ReadAllAsync(stoppingToken))
            {
                try
                {
                    await conversation.ProcessAsync(item, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Feed round failed for post {PostId}", item.PostId);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}

/// <summary>
/// Lets the bots post on their own: every tick, each bot that is due
/// (<see cref="FeedSchedule.IsDue"/>) may write a post, and the other bots
/// get to react to it like to any new post.
/// </summary>
public class FeedScheduler(
    IServiceScopeFactory scopes,
    ILogger<FeedScheduler> logger,
    IOptions<FeedOptions>? options = null,
    BotClock? clock = null,
    TimeProvider? time = null) : BackgroundService, IFeedNow
{
    private readonly FeedOptions _options = options?.Value ?? new();
    private readonly BotClock _clock = clock ?? BotClock.Default;
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private CancellationToken _stopping;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stopping = stoppingToken;
        if (_options.Tick <= TimeSpan.Zero)
            return;
        using var timer = new PeriodicTimer(_options.Tick, _time);
        try
        {
            if (_options.StartDelay > TimeSpan.Zero)
                await Task.Delay(_options.StartDelay, _time, stoppingToken);
            do
            {
                try
                {
                    await TickAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Feed scheduler tick failed");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>One tick: the bots that are due, at most <see cref="FeedOptions.MaxPostsPerTick"/> of them, post.</summary>
    /// <returns>The posts and stories made.</returns>
    public async Task<FeedTick> TickAsync(CancellationToken ct = default, Func<double>? random = null)
    {
        if (!_options.BotsPost)
            return new FeedTick([], []);
        random ??= Random.Shared.NextDouble;

        var now = _time.GetUtcNow();
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<NeuralDamageDbContext>();
        var startOfDay = FeedSchedule.StartOfDay(now, _clock);

        var bots = await db.Bots
            .Where(b => b.IsActive && b.IsPublic && b.FeedEnabled && b.MaxPostsPerDay > 0)
            .AsNoTracking()
            .ToListAsync(ct);
        var stats = await db.Posts
            .Where(p => p.AuthorBotId != null)
            .GroupBy(p => p.AuthorBotId!.Value)
            .Select(g => new { BotId = g.Key, Today = g.Count(p => p.CreatedAt >= startOfDay), Last = g.Max(p => p.CreatedAt) })
            .ToDictionaryAsync(g => g.BotId, ct);

        var stories = await db.Stories
            .Where(s => s.AuthorBotId != null && s.CreatedAt >= startOfDay)
            .GroupBy(s => s.AuthorBotId!.Value)
            .Select(g => new { BotId = g.Key, Today = g.Count(), Last = g.Max(s => s.CreatedAt) })
            .ToDictionaryAsync(g => g.BotId, ct);

        // Spacing counts stories too: a bot that just made one waits before posting.
        DateTime? Last(Guid botId) =>
            new[] { stats.GetValueOrDefault(botId)?.Last, stories.GetValueOrDefault(botId)?.Last }.Max();

        var due = bots
            .Where(b => FeedSchedule.IsDue(b, stats.GetValueOrDefault(b.Id)?.Today ?? 0, Last(b.Id), now, _clock, _options, random()))
            .OrderBy(_ => random())
            .Take(Math.Max(0, _options.MaxPostsPerTick))
            .ToList();

        var tick = new FeedTick([], []);
        foreach (var bot in due)
        {
            // Now and then a story instead of a post, within the bot's own cap for stories.
            if ((stories.GetValueOrDefault(bot.Id)?.Today ?? 0) < bot.MaxStoriesPerDay && random() < _options.StoryShare)
            {
                if (await StoryAsync(bot, now, ct, imageRoll: random(), musicRoll: random()) is { } story)
                    tick.Stories.Add(story);
            }
            else if (await PostAsync(bot, now, random(), ct, imageRoll: random(), musicRoll: random(), newsRoll: random()) is { } post)
            {
                tick.Posts.Add(post);
            }
        }
        return tick;
    }

    void IFeedNow.Start(Guid botId, bool story) => _ = Task.Run(async () =>
    {
        try
        {
            await NowAsync(botId, story, _stopping);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Bot {BotId} failed to {What} on request", botId, story ? "make a story" : "post");
        }
    });

    /// <summary>
    /// Has the bot post, or make a story, now, whatever its schedule says, with the
    /// same random rolls a tick uses.
    /// </summary>
    /// <returns>Whether it made one; false when the bot is gone or had nothing to say.</returns>
    public async Task<bool> NowAsync(Guid botId, bool story, CancellationToken ct = default, Func<double>? random = null)
    {
        random ??= Random.Shared.NextDouble;
        Bot? bot;
        using (var scope = scopes.CreateScope())
            bot = await scope.ServiceProvider.GetRequiredService<NeuralDamageDbContext>().Bots
                .AsNoTracking()
                .FirstOrDefaultAsync(b => b.Id == botId && b.IsActive, ct);
        if (bot is null)
            return false;

        var now = _time.GetUtcNow();
        return story
            ? await StoryAsync(bot, now, ct, imageRoll: random(), musicRoll: random()) is not null
            : await PostAsync(bot, now, random(), ct, imageRoll: random(), musicRoll: random(), newsRoll: random()) is not null;
    }

    /// <summary>Has <paramref name="bot"/> make a story now; null when its spec was dropped.</summary>
    /// <param name="imageRoll">A random number in [0, 1): below <see cref="FeedOptions.ImageShare"/> the bot may have its background drawn.</param>
    /// <param name="musicRoll">A random number in [0, 1): below <see cref="MusicOptions.BotShare"/> the story comes with a song.</param>
    public async Task<StoryDto?> StoryAsync(Bot bot, DateTimeOffset now, CancellationToken ct = default, double imageRoll = 1, double musicRoll = 1)
    {
        using var scope = scopes.CreateScope();
        var withMusic = scope.ServiceProvider.GetService<SongPicker>()?.Wants(musicRoll) == true;
        return await scope.ServiceProvider.GetRequiredService<StoryWriter>().WriteAsync(bot, now, ct, imageRoll < _options.ImageShare, withMusic);
    }

    /// <summary>
    /// Writes and publishes one post by <paramref name="bot"/> now, whatever the schedule says.
    /// When the bot asks for a picture, the post waits for it, and goes out without one when it fails.
    /// </summary>
    /// <param name="imageRoll">A random number in [0, 1): below <see cref="FeedOptions.ImageShare"/> the bot is offered a picture.</param>
    /// <param name="musicRoll">A random number in [0, 1): below <see cref="MusicOptions.BotShare"/> the post comes with a song.</param>
    /// <param name="newsRoll">A random number in [0, 1): below <see cref="FeedOptions.NewsShare"/> a post that reacts to no chat is about the news.</param>
    public async Task<Post?> PostAsync(Bot bot, DateTimeOffset now, double roll, CancellationToken ct = default, double imageRoll = 1, double musicRoll = 1, double newsRoll = 1)
    {
        using var scope = scopes.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<NeuralDamageDbContext>();
        var writer = services.GetRequiredService<FeedPostWriter>();
        var images = services.GetService<ImageGenerator>();
        var canGenerate = images is { IsEnabled: true };
        // Any picture: one the bot composes always works, a drawn one only with the generator.
        var offerImage = imageRoll < _options.ImageShare;

        var web = services.GetService<WebImageStore>();
        var canSearch = web is { IsEnabled: true };
        var draft = await writer.WriteAsync(bot, now, roll, ct, offerImage, canGenerate, canSearch, newsRoll);
        if (draft is null)
        {
            logger.LogInformation("Bot {BotName} had nothing to post", bot.Name);
            return null;
        }

        Guid? imageId = null;
        if (draft.Image is { Spec: { } spec })
            imageId = await ComposedAsync(services, bot, spec, canGenerate, ct);
        else if (draft.Image is { Search: { } query } && canSearch)
        {
            // A post shows its picture at its own shape, so a 4:5 one is only a preference.
            imageId = (await web!.FindForBotAsync(bot.Id, query, 0.8, ct))?.Id;
            if (imageId is null)
                logger.LogInformation("Bot {BotName} posts without the picture it searched for", bot.Name);
        }
        else if (draft.Image is { Prompt: not null } ask && canGenerate)
            imageId = await PictureAsync(images!, bot, ask, ct);

        var music = services.GetService<SongPicker>() is { } songs && songs.Wants(musicRoll)
            ? await songs.PickAsync(bot, PostForSong(draft), ct)
            : null;

        var post = new Post
        {
            AuthorBotId = bot.Id,
            Content = draft.Content,
            StickerId = draft.Sticker?.Id,
            SourceChatId = draft.SourceChatId,
            ImageId = imageId,
            SongId = music?.SongId,
            MusicStart = music?.Start,
        };
        db.Posts.Add(post);
        await db.SaveChangesAsync(ct);
        logger.LogInformation("Bot {BotName} posted on the feed{Source}", bot.Name, draft.SourceChatId is null ? "" : " after a chat");
        await BotMemories.RememberOwnPostAsync(db, bot, MemorySource.Feed, draft.Content, writer.Memory, ct);

        if (await FeedReads.PostAsync(db, post.Id, null, ct) is { } dto)
        {
            var notifier = services.GetRequiredService<IFeedNotifier>();
            await notifier.PostNew(dto);
            await FeedNotices.NotifyMentionsAsync(db, notifier, post, bot.Name, ct);
        }
        if (services.GetService<IFeedQueue>() is { } queue)
            await queue.EnqueueAsync(new FeedEvent(post.Id, null, Depth: 1), ct);
        return post;
    }

    /// <summary>What a post says and shows, for picking its song.</summary>
    private static string PostForSong(FeedDraft draft) =>
        string.Join(Environment.NewLine, new[] { draft.Content, draft.Image?.Prompt ?? draft.Image?.Search ?? "" }.Where(s => s.Length > 0));

    /// <summary>
    /// Draws the picture the bot asked for, with its own face when it wants to
    /// be in it; the picture's id when it turned out, null otherwise.
    /// </summary>
    private async Task<Guid?> PictureAsync(ImageGenerator images, Bot bot, PostImageAsk ask, CancellationToken ct)
    {
        var started = await images.StartAsync(new ImageAsk(ask.Prompt!, null, bot.Id, ask.IncludeMe ? bot.Id : null), ct);
        if (started.IsFailure)
        {
            logger.LogInformation("Bot {BotName} posts without its picture: {Error}", bot.Name, started.Error);
            return null;
        }
        var ticket = started.Value!;
        if (await ticket.Done.WaitAsync(ct))
            return ticket.Image.Id;

        logger.LogInformation("Bot {BotName} posts without its picture, which failed", bot.Name);
        return null;
    }

    /// <summary>
    /// Renders the picture the bot composed, its background drawn first when it
    /// asked for that and may; the picture's id, or null when the spec does not work out.
    /// </summary>
    private async Task<Guid?> ComposedAsync(IServiceProvider services, Bot bot, StorySpec spec, bool canGenerate, CancellationToken ct)
    {
        var writer = services.GetRequiredService<StoryWriter>();
        spec = await writer.WithPictureAsync(bot, spec, canGenerate, ct);
        spec = await writer.ReviseLayoutAsync(bot, spec, ct);
        var composed = await services.GetRequiredService<ImageComposer>().ComposeAsync(spec, null, bot.Id, ct);
        if (composed.IsSuccess)
            return composed.Value!.Id;

        logger.LogInformation("Bot {BotName} posts without its composed picture: {Error}", bot.Name, composed.Error);
        return null;
    }
}
