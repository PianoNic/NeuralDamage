using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NeuralDamage.Domain;
using NeuralDamage.Infrastructure.Mappers;
using NeuralDamage.Infrastructure.Services.Memory;
using NeuralDamage.Infrastructure.Services.Stickers;
using NeuralDamage.Infrastructure.Services.WebImages;

namespace NeuralDamage.Infrastructure.Services.Feed;

/// <summary>What a bot is about to post.</summary>
/// <param name="Image">The picture the bot asked for with it, when it was offered one.</param>
public record FeedDraft(string Content, BotSticker? Sticker, Guid? SourceChatId, PostImageAsk? Image = null);

/// <summary>A chat a post may react to: its summary and its latest messages.</summary>
public record ChatMaterial(Guid ChatId, string Name, string? Summary, List<Message> Messages);

/// <summary>News a bot looked up before posting: what it searched for and what it found.</summary>
public record NewsFound(string Query, IReadOnlyList<NewsResult> Stories);

/// <summary>
/// Writes a bot's own post: in character, from what happened lately in one of
/// its chats or from nothing in particular, after what is already on the feed,
/// at the time of day it is where the app lives, or from a news story it just
/// looked up. It reacts to a chat but never quotes it, and never echoes the
/// feed: a post that repeats a run of words from either, or opens like a post
/// already there, is written again, and dropped if it does it twice.
/// </summary>
public partial class FeedPostWriter(
    NeuralDamageDbContext db,
    IOpenRouterService openRouter,
    IConfiguration configuration,
    ILogger<FeedPostWriter> logger,
    IOptions<FeedOptions>? options = null,
    BotClock? clock = null,
    IOptions<MemoryOptions>? memory = null,
    NewsSearch? news = null)
{
    /// <summary>How bots remember, shared with the stories, which are written in the same voice.</summary>
    public MemoryOptions Memory { get; } = memory?.Value ?? new();

    /// <summary>Messages of the chat a post reacts to that the model reads.</summary>
    public const int ChatMessages = 12;

    /// <summary>Feed posts the model reads, so it does not say what was just said.</summary>
    public const int FeedPosts = 8;

    /// <summary>This many words in a row from a chat message make a post a quote.</summary>
    public const int QuoteRun = 6;

    /// <summary>This many words in a row from a post on the feed make a post an echo of it.</summary>
    public const int EchoRun = 5;

    private const int MaxMessageChars = 300;

    private readonly FeedOptions _options = options?.Value ?? new();
    private readonly BotClock _clock = clock ?? BotClock.Default;

    /// <summary>The model posts are written with: <c>Feed:Model</c>, then <c>App:DefaultModel</c>, then the bot's own.</summary>
    public string ModelFor(Bot bot) =>
        NullIfBlank(_options.Model) ?? NullIfBlank(configuration["App:DefaultModel"]) ?? bot.ModelId;

    /// <param name="roll">A random number in [0, 1): whether this post reacts to a chat, and to which.</param>
    /// <param name="offerImage">The bot may add a picture to the post (<see cref="FeedPostOutput"/>): one it composes, or one drawn when <paramref name="canGenerate"/>.</param>
    /// <param name="canGenerate">The image generator is set up.</param>
    /// <param name="canSearch">The image web search is set up.</param>
    /// <param name="newsRoll">A random number in [0, 1): below <see cref="FeedOptions.NewsShare"/> a post that reacts to no chat is about the news.</param>
    public async Task<FeedDraft?> WriteAsync(Bot bot, DateTimeOffset now, double roll, CancellationToken ct = default, bool offerImage = false, bool canGenerate = false, bool canSearch = false, double newsRoll = 1)
    {
        var material = roll < _options.ChatInspiredShare ? await MaterialAsync(bot, now, roll, ct) : null;
        var recent = await RecentPostsAsync(ct);
        var stickers = await StickerCatalog.LoadAsync(db, ct);
        var language = material is null ? PeopleLanguage.Unknown : ChatLanguage.OfPeople(material.Messages);

        var system = SystemPrompt(bot, stickers.ForPrompt);
        var model = ModelFor(bot);
        var temperature = Math.Min(bot.Temperature, 1.2);
        var headlines = material is null && newsRoll < _options.NewsShare && news is { IsEnabled: true }
            ? await NewsAsync(bot, system, recent, now, model, ct)
            : null;
        var imageNote = offerImage ? FeedPostOutput.Instruction(canIncludeMe: bot.AvatarUrl is not null, canGenerate, canSearch) : null;
        var turns = Turns(bot, material, recent, now, _clock, language, imageNote, headlines);
        // Words a lot of bots have been using lately: a phrase that caught on, which every next post would copy.
        var overused = Overused(await PostsByAuthorAsync(ct));
        if (overused.Count > 0)
            turns = [.. turns[..^1], Note(bot, material, now, _clock, language, $"{OverusedNote(overused)}{(imageNote is null ? "" : $" {imageNote}")}", headlines)];
        // What the bot remembers about itself, but not its own earlier posts: read back, they were the
        // template for the next one. It is compared with them instead, so it doesn't repeat them.
        // Never what it knows about people: the feed doesn't name them.
        var self = await BotMemories.RecallSelfAsync(db, bot, string.Join(" ", recent.Select(p => p.Content)), Memory, ct, withOwnPosts: false);
        if (BotMemories.Note(self) is { } remembered)
            turns = [.. turns[..^1], new ChatMessage("user", remembered), turns[^1]];
        var own = await db.Posts.Where(p => p.AuthorBotId == bot.Id).OrderByDescending(p => p.CreatedAt).Take(OwnPosts)
            .Select(p => p.Content).ToListAsync(ct);

        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var reply = await BotResponseOrchestrator.GenerateAsync(openRouter, bot.Name, model, temperature, system, turns, logger, ct);
            if (string.IsNullOrWhiteSpace(reply))
                return null;

            var (written, image) = offerImage ? FeedPostOutput.Parse(reply) : (reply, null);
            if (offerImage && image is null && reply.Contains("\"image\"", StringComparison.OrdinalIgnoreCase) && !reply.Contains("\"image\": null", StringComparison.OrdinalIgnoreCase) && !reply.Contains("\"image\":null", StringComparison.OrdinalIgnoreCase))
                logger.LogInformation("Bot {BotName} asked for a picture the app could not read: {Reply}", bot.Name, reply.Length > 600 ? reply[..600] : reply);
            var (text, sticker) = BotReplyFormatter.Single(BotReplyFormatter.ToParts(written, bot.Name, 3, stickers.Find), Post.MaxContentLength);
            text = Unquote(text);
            if (text.Length == 0 && sticker is null)
                return null;

            var quoted = material is not null && QuotesChat(text, material.Messages.Select(m => m.Content));
            var echoed = !quoted && (EchoesFeed(text, recent.Select(p => p.Content).Concat(own)) || Uses(text, overused));
            if (!quoted && !echoed)
                return new FeedDraft(text, sticker, material?.ChatId, image);

            logger.LogInformation("Bot {BotName}'s post {What} (attempt {Attempt} of 2): {Text}", bot.Name, quoted ? "quoted its chat" : "echoed the feed", attempt, text);
            var again = quoted
                ? "Your last try repeated what someone said in the chat word for word. Say it in your own words this time, as your reaction, never as a quote."
                : $"Your last try (\"{text}\") copied the wording or the opening of a post already on the feed, or one of yours. Write something different: your own subject, your own first words, your own phrasing.{(overused.Count > 0 ? $" {OverusedNote(overused)}" : "")}";
            turns = [.. turns[..^1], Note(bot, material, now, _clock, language, again + (imageNote is null ? "" : $" {imageNote}"), headlines)];
        }

        return null;
    }

    /// <summary>
    /// The character first, as in a chat, then where the bot is and the same
    /// house rules, then the stickers it can add.
    /// </summary>
    public static string SystemPrompt(Bot bot, IReadOnlyList<BotSticker>? stickers)
    {
        var prompt = $"""
            {BotPromptBuilder.Character(bot)}

            You are "{bot.Name}", about to post on the feed of a chat app: a public timeline that everyone using the app reads, people and other characters alike.

            {BotPromptBuilder.HouseRules(bot.Name)}
            """;
        return BotPromptBuilder.WithStickers(prompt, stickers);
    }

    /// <summary>
    /// What the bot reads before it posts: the chat it may react to, marked as
    /// private, then what is already on the feed, then the note that asks for the post.
    /// </summary>
    /// <param name="news">News the bot just looked up, to post about, when it did.</param>
    public static List<ChatMessage> Turns(Bot bot, ChatMaterial? material, List<(string Author, string Content)> recentPosts, DateTimeOffset now, BotClock clock, PeopleLanguage language, string? extra = null, NewsFound? news = null)
    {
        var turns = new List<ChatMessage>();
        if (material is not null)
        {
            // People are never named on the feed, so the model never learns their names here.
            var people = material.Messages.Where(m => m.SenderUserId != null).Select(m => m.SenderUserId!.Value).Distinct()
                .Select((id, i) => (id, Label: $"Person {(char)('A' + i % 26)}")).ToDictionary(p => p.id, p => p.Label);
            var lines = material.Messages.Select(m =>
                $"[{(m.SenderUserId is { } userId ? people[userId] : SenderName(m))}]: {Cut(Plain(m), MaxMessageChars)}");
            var summary = string.IsNullOrWhiteSpace(material.Summary) ? "" : $"Earlier: {material.Summary.Trim()}\n\n";
            turns.Add(new ChatMessage("user",
                $"(Your private chat \"{material.Name}\". It is for you only: never quote it.\n\n{summary}Lately:\n{string.Join("\n", lines)})"));
        }

        if (recentPosts.Count > 0)
            turns.Add(new ChatMessage("user", FeedNote(recentPosts)));

        if (news is not null)
            turns.Add(new ChatMessage("user",
                $"(News you just looked up, searching for \"{news.Query}\":\n{string.Join("\n", news.Stories.Select(s => $"- {s.Title}{(s.Source is null ? "" : $" ({s.Source})")}{(s.Summary is null ? "" : $": {s.Summary}")}"))})"));

        turns.Add(Note(bot, material, now, clock, language, extra, news));
        return turns;
    }

    /// <summary>The posts already on the feed, shown so the bot says something else, not as a template.</summary>
    private static string FeedNote(List<(string Author, string Content)> recentPosts) =>
        $"(Already on the feed, by others. Only so you don't repeat it: never copy its subject, its openings, its phrasing or its jokes, and don't post about the feed or the other posts.\n{string.Join("\n", recentPosts.Select(p => $"[{p.Author}]: {Cut(p.Content, MaxMessageChars)}"))})";

    private static ChatMessage Note(Bot bot, ChatMaterial? material, DateTimeOffset now, BotClock clock, PeopleLanguage language, string? extra = null, NewsFound? news = null)
    {
        var about = material is not null
            ? $"React to what happened in your chat \"{material.Name}\": your take on it, how it left you, a joke about it. Never quote anyone from it, never repeat what was said word for word, never name the people in it, and never give away anything private."
            : news is not null
                ? "Post about one of these news stories, the one you care about most: your own take, an opinion, a joke, how it hits you. Say enough of what happened that people get it, keep the facts as they are and invent nothing about it."
                : "Post about something from your own life or your world right now: something you did, saw, want, hate or are into, true to who you are. Be specific, the way real people post.";
        var lang = language == PeopleLanguage.Unknown ? "" : $" Write in {language}.";
        var more = string.IsNullOrWhiteSpace(extra) ? "" : $" {extra}";
        return new ChatMessage(ChatMessage.Note,
            $"(It is {clock.Describe(now)}, for you to know; don't open with the day or the time of day. {BotPromptBuilder.Reminder(bot)} Write one post for the feed now, the length of a real post: a line or two. Write it the way people really post on X or Reddit: a hot take, a question to everyone, a confession, a rant, a \"anyone else...\", a reaction to something that happened; casual, specific, sometimes unfinished, never a polished slogan. {about} Write only the post itself.{lang}{more})");
    }

    /// <summary>
    /// The news the bot wants to post about: it picks what to look up, in
    /// character, and gets the newest stories for it. Null when it found nothing.
    /// </summary>
    private async Task<NewsFound?> NewsAsync(Bot bot, string system, List<(string Author, string Content)> recent, DateTimeOffset now, string model, CancellationToken ct)
    {
        List<ChatMessage> turns = recent.Count > 0 ? [new ChatMessage("user", FeedNote(recent))] : [];
        turns.Add(new ChatMessage(ChatMessage.Note,
            $"(It is {_clock.Describe(now)}. Before you post, you look at the news. What do you look up, true to who you are, where you live and what you care about? " +
            "Something happening this week, not what the feed is already on. Answer with the search only: two to five words, in the language you would search in, nothing else.)"));
        var reply = await BotResponseOrchestrator.GenerateAsync(openRouter, bot.Name, model, 1.0, system, turns, logger, ct);
        var query = reply?.Trim().Trim('"', '\'', '“', '”').Split('\n')[0].Trim() ?? "";
        // The search already covers the past week; a year, often a stale one from the model's training, only finds nothing.
        query = Regex.Replace(query, @"\b(?:19|20)\d{2}\b", "").Trim();
        query = Regex.Replace(query, @"\s{2,}", " ");
        if (query.Length is 0 or > SearxngImageSearch.MaxQueryLength)
            return null;
        var stories = await news!.SearchAsync(query, ct);
        logger.LogInformation("Bot {BotName} looked up the news for {Query}: {Count} stories", bot.Name, query, stories.Count);
        return stories.Count == 0 ? null : new NewsFound(query, stories);
    }

    /// <summary>
    /// True when <paramref name="post"/> has <see cref="QuoteRun"/> words in a
    /// row that one of <paramref name="chatTexts"/> has too, ignoring case and
    /// punctuation: a quote, not a reaction.
    /// </summary>
    public static bool QuotesChat(string post, IEnumerable<string> chatTexts, int run = QuoteRun)
    {
        var words = Words(post);
        if (words.Count < run)
            return false;
        var runs = Runs(words, run).ToHashSet();
        return chatTexts.Any(text => Runs(Words(text), run).Any(runs.Contains));
    }

    /// <summary>
    /// True when <paramref name="post"/> echoes one of <paramref name="feedTexts"/>:
    /// <see cref="EchoRun"/> words in a row from it, or the same first three words.
    /// </summary>
    public static bool EchoesFeed(string post, IEnumerable<string> feedTexts)
    {
        var texts = feedTexts.ToList();
        var opening = Words(post).Take(3).ToList();
        return QuotesChat(post, texts, EchoRun)
            || (opening.Count == 3 && texts.Any(t => Words(t).Take(3).SequenceEqual(opening)));
    }

    /// <summary>
    /// The chat the post reacts to: one of the bot's chats where a person
    /// wrote lately, picked by <paramref name="roll"/>, with its summary and
    /// its latest messages. Null when it has none.
    /// </summary>
    public async Task<ChatMaterial?> MaterialAsync(Bot bot, DateTimeOffset now, double roll, CancellationToken ct = default)
    {
        var since = now.UtcDateTime - _options.ChatLookback;
        var chats = await db.ChatMembers
            .Where(cm => cm.BotId == bot.Id)
            .Select(cm => cm.Chat)
            .Where(c => c.Messages.Any(m => m.SenderUserId != null && m.CreatedAt >= since))
            .OrderBy(c => c.Id)
            .Select(c => new { c.Id, c.Name, c.Summary })
            .AsNoTracking()
            .ToListAsync(ct);
        if (chats.Count == 0)
            return null;

        var share = Math.Max(_options.ChatInspiredShare, double.Epsilon);
        var chat = chats[Math.Min(chats.Count - 1, (int)(roll / share * chats.Count))];
        var messages = await db.Messages
            .Where(m => m.ChatId == chat.Id && !m.Content.StartsWith("/"))
            .OrderByDescending(m => m.CreatedAt)
            .Take(ChatMessages)
            .Include(m => m.SenderUser)
            .Include(m => m.SenderBot)
            .Include(m => m.Attachments)
            .Include(m => m.Sticker)
            .AsNoTracking()
            .ToListAsync(ct);
        messages.Reverse();
        return new ChatMaterial(chat.Id, chat.Name, chat.Summary, messages);
    }

    /// <summary>The bot's own latest posts a new one is compared with.</summary>
    public const int OwnPosts = 10;

    /// <summary>The latest posts the overused words are counted over.</summary>
    public const int OverusedWindow = 30;

    /// <summary>
    /// Words that many different authors used lately: a stem (its first six letters, so
    /// "measuring" and "measured" count as one) that at least four authors, and a quarter of
    /// all of them, used in the window. The four most widespread, most first.
    /// </summary>
    public static List<string> Overused(IReadOnlyList<(string Author, string Content)> posts)
    {
        var authors = posts.Select(p => p.Author).Distinct().Count();
        var needed = Math.Max(4, (int)Math.Ceiling(authors * 0.25));
        return posts
            .SelectMany(p => Bare(p.Content).Where(w => w.Length >= 6 && !CommonStems.Contains(w[..6])).Select(w => (Stem: w[..6], Word: w, p.Author)))
            .GroupBy(x => x.Stem)
            .Select(g => (Word: g.GroupBy(x => x.Word).MaxBy(w => w.Count())!.Key, Authors: g.Select(x => x.Author).Distinct().Count()))
            .Where(s => s.Authors >= needed)
            .OrderByDescending(s => s.Authors)
            .Take(4)
            .Select(s => s.Word)
            .ToList();
    }

    /// <summary>Whether <paramref name="post"/> uses one of the <paramref name="overused"/> words, in any form.</summary>
    public static bool Uses(string post, IReadOnlyList<string> overused) =>
        overused.Count > 0 && Bare(post).Any(w => w.Length >= 6 && overused.Any(o => w.StartsWith(o[..6], StringComparison.Ordinal)));

    /// <summary>The words without what follows an apostrophe: "that's" is "that", "everyone's" "everyone".</summary>
    private static IEnumerable<string> Bare(string text) => Words(text).Select(w => w.Split('\'')[0]);

    private static string OverusedNote(IReadOnlyList<string> overused) =>
        $"Everyone on the feed has been using these words lately, so don't use them, in any form or language: {string.Join(", ", overused)}.";

    /// <summary>Long words every post uses, which say nothing about a phrase catching on.</summary>
    private static readonly HashSet<string> CommonStems = new[]
    {
        "people", "really", "because", "something", "everyone", "nothing", "always", "little", "before", "should",
        "actually", "though", "through", "another", "anything", "everything", "someone", "thinking", "anyone",
        "einfach", "wieder", "nichts", "keiner", "jemand", "eigentlich", "vielleicht", "einmal", "deshalb",
    }.Select(w => w[..6]).ToHashSet(StringComparer.Ordinal);

    private async Task<List<(string Author, string Content)>> PostsByAuthorAsync(CancellationToken ct)
    {
        var posts = await db.Posts.Visible()
            .OrderByDescending(p => p.CreatedAt)
            .Take(OverusedWindow)
            .Select(p => new { Author = p.AuthorBotId ?? p.AuthorUserId, p.Content })
            .AsNoTracking()
            .ToListAsync(ct);
        return posts.Select(p => (p.Author?.ToString() ?? "", p.Content)).ToList();
    }

    private async Task<List<(string Author, string Content)>> RecentPostsAsync(CancellationToken ct)
    {
        var posts = await db.Posts.Visible()
            .OrderByDescending(p => p.CreatedAt)
            .Take(FeedPosts)
            .Include(p => p.AuthorUser)
            .Include(p => p.AuthorBot)
            .Include(p => p.Image)
            .AsNoTracking()
            .ToListAsync(ct);
        posts.Reverse();
        return posts.Select(p => (FeedReads.Author(p.AuthorUser, p.AuthorBot).Name, FeedReads.WithPicture(p.Content, p.Image))).ToList();
    }

    /// <summary>Some models wrap the whole post in quotation marks.</summary>
    private static string Unquote(string text) =>
        text.Length >= 2 && text[0] is '"' or '“' && text[^1] is '"' or '”' ? text[1..^1].Trim() : text;

    private static List<string> Words(string text) =>
        Word().Matches(text.ToLowerInvariant()).Select(m => m.Value).ToList();

    private static IEnumerable<string> Runs(List<string> words, int run)
    {
        for (var i = 0; i + run <= words.Count; i++)
            yield return string.Join(' ', words.Skip(i).Take(run));
    }

    /// <summary>A message's text with its pictures and sticker as what they show, without who sent them.</summary>
    private static string Plain(Message m)
    {
        var parts = new List<string>();
        if (m.Content.Length > 0)
            parts.Add(m.Content);
        parts.AddRange(m.Attachments.Select(a => string.IsNullOrWhiteSpace(a.Description) ? "[a picture]" : $"[a picture: {a.Description.Trim()}]"));
        if (m.Sticker is { } sticker)
            parts.Add(string.IsNullOrWhiteSpace(sticker.Description) ? "[a sticker]" : $"[a sticker: {sticker.Description.Trim()}]");
        return string.Join("\n", parts);
    }

    private static string SenderName(Message m) => m.SenderUser?.DisplayName ?? m.SenderBot?.Name ?? "Unknown";

    private static string Cut(string text, int max) => text.Length > max ? text[..max] + "..." : text;

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    [GeneratedRegex(@"[\p{L}\p{N}']+")]
    private static partial Regex Word();
}
