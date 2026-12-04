using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NeuralDamage.Domain;

namespace NeuralDamage.Infrastructure.Services.BotDecision;

/// <summary>
/// Jev decides what every bot does with a message, in one call: one
/// <c>choice</c> question per bot, each judged on that bot's persona and the
/// message alone, plus one <c>score</c> question on how the conversation is
/// going, which holds back bots answering bots once they start going in
/// circles. The code only turns the probabilities into actions, and keeps a
/// person's @mention or reply for the bots it is directed at: only they may
/// reply to it, the others can still react.
/// </summary>
public class BotDecisionEngine(
    NeuralDamageDbContext db,
    IDecisionsClient decisions,
    BotRankingOptions ranking,
    ILogger<BotDecisionEngine> logger,
    IOptions<BotBehaviorOptions>? options = null,
    Random? random = null) : IBotDecisionEngine
{
    public const string Reply = "reply";
    public const string ReactLaugh = "react_laugh";
    public const string ReactLove = "react_love";
    public const string ReactWow = "react_wow";
    public const string ReactThumbs = "react_thumbs";
    public const string ReactDead = "react_dead";
    public const string ReactFire = "react_fire";
    public const string ReactSob = "react_sob";
    public const string Quiet = "quiet";
    public const string Sticker = "sticker";

    /// <summary>
    /// The options every bot is asked about, and what each means. The react
    /// options count together: Jev spreads a reaction over the emojis that fit.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> Criteria = new Dictionary<string, string>
    {
        [Reply] = "They have something to say about it, or it is addressed to them.",
        [ReactLaugh] = "They find it funny but have nothing to add.",
        [ReactLove] = "They like it or agree, without writing anything.",
        [ReactWow] = "It surprises or impresses them.",
        [ReactThumbs] = "A quick acknowledgement is enough.",
        [ReactDead] = "It is outrageously funny, or a roast lands.",
        [ReactFire] = "Hype, or a great line.",
        [ReactSob] = "Crying laughing, or it is so sad.",
        [Quiet] = "It doesn't concern them; they scroll past.",
    };

    /// <summary>
    /// In a group chat a bot can also answer with a sticker alone, the way
    /// people answer with a meme instead of words.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> ChatCriteria = new Dictionary<string, string>(Criteria)
    {
        [Sticker] = "They'd answer with just a sticker, a meme or reaction picture, instead of words.",
    };

    private const int HistoryMessages = 10;
    private const int MaxMessageChars = 400;
    private const int MaxSystemPromptChars = 500;

    private readonly BotBehaviorOptions _options = options?.Value ?? new();
    private readonly Random _random = random ?? Random.Shared;

    public async Task<List<BotVerdict>> DecideAsync(Guid chatId, Message message, List<Bot> bots, CancellationToken ct = default)
    {
        if (bots.Count == 0)
            return [];

        var keyed = bots.Select((bot, i) => (Key: $"bot_{i}", Bot: bot)).ToList();
        var state = await BuildStateAsync(chatId, message, keyed, ct);
        var botReactions = await db.Reactions.CountAsync(r => r.MessageId == message.Id && r.BotId != null, ct);
        return await DecideAsync(new DecisionRound(
            GroupChat,
            $"message {message.Id}",
            state,
            FromBot: message.SenderBotId is not null,
            Addressed(message, bots).Select(b => b.Id).ToHashSet(),
            (repliers, token) => RepliesLastMinuteAsync(chatId, repliers, token),
            ReactionRoom: ranking.MaxReactionsPerMessage - botReactions), keyed, ct);
    }

    /// <summary>Where the bots are, for the questions: "this group chat".</summary>
    public const string GroupChat = "group chat";

    /// <summary>
    /// The one Jev call and everything after it, wherever the conversation is:
    /// a chat, or a thread on the feed. The caller builds the state Jev reads
    /// and says who the message is addressed to and how to count the bots'
    /// recent replies; the thresholds, the health bands, the fallback and the
    /// caps are the same everywhere.
    /// </summary>
    public async Task<List<BotVerdict>> DecideAsync(DecisionRound round, List<(string Key, Bot Bot)> keyed, CancellationToken ct = default)
    {
        if (keyed.Count == 0)
            return [];

        var state = round.State;
        var questions = keyed.ToDictionary(k => k.Key, k => Question(k.Key, round.Place));
        questions[HealthKey] = round.Place == GroupChat ? HealthQuestion : HealthQuestionFor(round.Place);

        DecisionsResponse? response;
        try
        {
            response = await decisions.DecideAsync(state, questions, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Decisions call failed for {Subject}", round.Subject);
            response = null;
        }

        // The health only holds back bots answering bots: a person is always
        // answered as usual, which is also what brings the bots back.
        var health = response?.Answers?.GetValueOrDefault(HealthKey) is { } healthAnswer ? Health(healthAnswer) : null;
        var band = round.FromBot && health is { } h
            ? h >= ranking.SilentHealth ? HealthBand.Silent : h >= ranking.CautiousHealth ? HealthBand.Cautious : HealthBand.Normal
            : HealthBand.Normal;
        var replyThreshold = band == HealthBand.Cautious ? Math.Max(ranking.ReplyThreshold, ranking.CautiousReplyThreshold) : ranking.ReplyThreshold;

        // A person who @mentions bots, or replies to one, is directing the
        // message: only those bots may reply. Jev is still asked about every
        // bot, so the others can react or stay quiet.
        var addressed = keyed.Where(k => round.Addressed.Contains(k.Bot.Id)).Select(k => k.Bot).ToList();
        if (response?.Answers is not null && addressed.Count > 0)
            logger.LogInformation("{Subject} is addressed to {Bots}; only they may reply",
                round.Subject, string.Join(", ", addressed.Select(b => b.Name)));

        // A bot that has done most of the talking lately is less keen, so the
        // loudest character doesn't answer everything. Not when it was addressed.
        var talked = state.RecentMessages.Append(state.NewMessage).Where(m => m.IsBot)
            .GroupBy(m => m.Sender).ToDictionary(g => g.Key, g => g.Count());
        var decided = response?.Answers is { } answers
            ? keyed.Select(k => Map(k.Bot, answers.GetValueOrDefault(k.Key), replyThreshold,
                mayReply: addressed.Count == 0 || round.Addressed.Contains(k.Bot.Id),
                penalty: round.Addressed.Contains(k.Bot.Id) ? 0 : ranking.TalkativePenalty * talked.GetValueOrDefault(k.Bot.Name))).ToList()
            : Fallback(round, keyed.Select(k => k.Bot).ToList());

        if (response?.Answers is not null)
            logger.LogInformation("Jev for {Subject}: health {Health} ({Band}; {BotMessages} bot messages since a person, {Seconds}s, humans active {HumansActive}); {Answers} (cost {Cost})",
                round.Subject, health?.ToString("F2", CultureInfo.InvariantCulture) ?? "none", band, state.Flow.BotMessagesSinceLastHuman,
                state.Flow.SecondsSinceLastHuman, state.Flow.HumansActive,
                string.Join(", ", keyed.Select(k => Describe(k.Bot, response.Answers.GetValueOrDefault(k.Key)))),
                response.Usage?.Cost);

        decided = await RateCapAsync(round, decided, ct);

        // The safety cap: the likeliest repliers keep their turn. The health
        // band and the per-person budget can lower it.
        var budget = _options.MaxBotMessagesPerPersonMessage - state.Flow.BotMessagesSinceLastHuman;
        // Bots answering a bot take turns, one at a time: two answering the
        // same bot message each started a branch of their own, and the chat
        // fanned out into near-identical replies.
        var max = Math.Max(0, Math.Min(Math.Min(ranking.MaxReplies, budget), band switch
        {
            HealthBand.Silent => 0,
            HealthBand.Cautious => ranking.CautiousMaxReplies,
            _ => round.FromBot ? 1 : int.MaxValue,
        }));
        var capped = decided.Where(d => d.Action == BotAction.Reply)
            .OrderByDescending(d => d.Probability)
            .Skip(max)
            .Select(d => d.Bot.Id)
            .ToHashSet();

        // In a real group one or two people answer and the rest let it be: in a
        // chat, each bot already answering makes the next one need to be keener
        // to join in. Bots a person addressed always answer.
        if (round.Place == GroupChat && addressed.Count == 0)
        {
            var crowd = 0;
            foreach (var d in decided.Where(d => d.Action == BotAction.Reply && !d.StickerOnly && !capped.Contains(d.Bot.Id)).OrderByDescending(d => d.Probability))
            {
                // Jev rates most bots keen on most messages, so the step alone
                // rarely stops a second one: past the first, each joins only by chance.
                if (d.Probability < replyThreshold + crowd * ranking.CrowdStep || (crowd > 0 && _random.NextDouble() >= ranking.CrowdJoinChance))
                    capped.Add(d.Bot.Id);
                else
                    crowd++;
            }
        }
        // One sticker per message is a joke; more is noise.
        capped.UnionWith(decided.Where(d => d.StickerOnly && !capped.Contains(d.Bot.Id))
            .OrderByDescending(d => d.Probability).Skip(1).Select(d => d.Bot.Id));
        if (capped.Count > 0)
            logger.LogInformation("Reply cap of {Max} reached ({BotMessages} bot messages since a person wrote, health {Band}); {Count} bot(s) stay quiet",
                max, state.Flow.BotMessagesSinceLastHuman, band, capped.Count);

        // A capped bot that would also have reacted still does.
        decided = decided
            .Select(d => capped.Contains(d.Bot.Id) ? WithoutReply(d) : d)
            .ToList();

        return CapReactions(round, decided);
    }

    private static BotVerdict WithoutReply(BotVerdict d) =>
        d.Emoji is null ? d with { Action = BotAction.Quiet, StickerOnly = false } : d with { Action = BotAction.React, StickerOnly = false };

    /// <summary>
    /// At most <see cref="DecisionRound.ReactionRoom"/> bots react, the most
    /// likely reactions first, and each one that does is logged.
    /// </summary>
    private List<BotVerdict> CapReactions(DecisionRound round, List<BotVerdict> decided)
    {
        var reacting = decided.Where(d => d.Reacts).OrderByDescending(d => d.ReactProbability).ToList();
        var room = Math.Max(0, round.ReactionRoom ?? int.MaxValue);
        var dropped = reacting.Skip(room).Select(d => d.Bot.Id).ToHashSet();
        if (dropped.Count > 0)
            logger.LogInformation("Reaction cap reached for {Subject}; {Count} bot(s) don't react", round.Subject, dropped.Count);

        foreach (var d in reacting.Take(room))
            logger.LogInformation("Bot {Bot} reacts to {Subject} with {Emoji} (react total {Total})",
                d.Bot.Name, round.Subject, d.Emoji, d.ReactProbability.ToString("F2", CultureInfo.InvariantCulture));

        return decided
            .Select(d => !dropped.Contains(d.Bot.Id) ? d
                : d.Action == BotAction.React ? d with { Action = BotAction.Quiet, Emoji = null }
                : d with { Emoji = null })
            .ToList();
    }

    public static DecisionQuestion Question(string key, string place = GroupChat) => new(
        "choice",
        $"What would the person in `bots.{key}`, going only by their persona, naturally do with `new_message` in this {place}?",
        place == GroupChat ? ChatCriteria : Criteria);

    public const string HealthKey = "conversation_health";

    /// <summary>The levels of <see cref="HealthQuestion"/>, lowest (healthiest) first.</summary>
    public static readonly IReadOnlyList<string> HealthLevels =
    [
        "People are in the conversation and the bots add to it.",
        "The bots are mostly talking among themselves, but it is still on topic and fun to read.",
        "The bots are going in circles, repeating themselves, drifting off topic, or drowning out the people.",
    ];

    public static readonly DecisionQuestion HealthQuestion = HealthQuestionFor(GroupChat);

    public static DecisionQuestion HealthQuestionFor(string place) => new(
        "score",
        $"How is this {place} going right now, judging `recent_messages`, `new_message` and `flow`?",
        HealthLevels);

    /// <summary>Jev's expected level, or the one its probabilities give when it left the score out.</summary>
    private static double? Health(DecisionAnswer answer) =>
        answer.Score ?? (answer.Probabilities is { Count: > 0 } p
            ? p.Sum(kv => double.TryParse(kv.Key, CultureInfo.InvariantCulture, out var level) ? level * kv.Value : 0)
            : null);

    private enum HealthBand
    {
        Normal,
        Cautious,
        Silent,
    }

    /// <summary>
    /// A bot replies when Jev chose <c>reply</c> above the reply threshold, and
    /// it may. The react options count together, since Jev spreads a reaction
    /// over the emojis that fit: a bot that doesn't reply reacts when their sum
    /// clears <see cref="BotRankingOptions.ReactThreshold"/>, and one that
    /// replies also reacts when it clears <see cref="BotRankingOptions.ReplyAndReactThreshold"/>,
    /// both with the likeliest emoji.
    /// </summary>
    /// <param name="penalty">Taken off the reply probability: how much of the recent talking the bot did.</param>
    private BotVerdict Map(Bot bot, DecisionAnswer? answer, double replyThreshold, bool mayReply = true, double penalty = 0)
    {
        if (answer?.Choice is not { } choice)
            return new BotVerdict(bot, BotAction.Quiet);

        var p = answer.Probabilities?.GetValueOrDefault(choice) ?? answer.Confidence ?? 0;
        var (emoji, reactTotal) = Reaction(answer, p);
        if (choice == Reply)
            p -= penalty;

        if (choice == Reply && mayReply && p >= replyThreshold)
            return new BotVerdict(bot, BotAction.Reply, reactTotal >= ranking.ReplyAndReactThreshold ? emoji : null, p, reactTotal);
        if (choice == Sticker && mayReply && p >= ranking.StickerThreshold)
            return new BotVerdict(bot, BotAction.Reply, null, p, reactTotal, StickerOnly: true);
        if (emoji is not null && reactTotal >= ranking.ReactThreshold)
            return new BotVerdict(bot, BotAction.React, emoji, reactTotal, reactTotal);
        return new BotVerdict(bot, BotAction.Quiet, Probability: p, ReactProbability: reactTotal);
    }

    /// <summary>
    /// The likeliest emoji and the probabilities of all the react options
    /// together. Without probabilities only the choice itself is known.
    /// </summary>
    private (string? Emoji, double Total) Reaction(DecisionAnswer answer, double p)
    {
        if (answer.Probabilities is not { Count: > 0 } probabilities)
            return ranking.Emojis.TryGetValue(answer.Choice!, out var chosen) ? (chosen, p) : (null, 0);

        var reacts = probabilities.Where(kv => ranking.Emojis.ContainsKey(kv.Key) && kv.Value > 0).ToList();
        if (reacts.Count == 0)
            return (null, 0);
        return (ranking.Emojis[reacts.MaxBy(kv => kv.Value).Key], reacts.Sum(kv => kv.Value));
    }

    /// <summary>
    /// Without Jev, something simple and predictable: the bots a person
    /// @mentioned or replied to answer, and nobody reacts. Nothing judges the
    /// conversation then, so a bot's message gets no bot replies at all.
    /// </summary>
    private List<BotVerdict> Fallback(DecisionRound round, List<Bot> bots)
    {
        var decided = bots.Select(bot => new BotVerdict(bot,
            round.Addressed.Contains(bot.Id) ? BotAction.Reply : BotAction.Quiet)).ToList();
        logger.LogWarning("Jev unavailable for {Subject}; only mentioned or replied-to bots answer: {Bots}",
            round.Subject, string.Join(", ", decided.Where(d => d.Action == BotAction.Reply).Select(d => d.Bot.Name)));
        return decided;
    }

    /// <summary>
    /// The bots a person's message is directed at: those it @mentions, the
    /// one it replies to, and the one whose story it answers. Empty for a
    /// bot's message, since every bot reply links what it answered and bots
    /// follow up on each other through Jev.
    /// </summary>
    public static HashSet<Bot> Addressed(Message message, IEnumerable<Bot> bots) =>
        message.SenderBotId is not null
            ? []
            : bots.Where(bot => IsMentioned(message.Content, bot) || message.ReplyTo?.SenderBotId == bot.Id || message.StoryAuthorBotId == bot.Id).ToHashSet();

    /// <summary>"@Rex", or "@" and one of the bot's aliases, as a whole word.</summary>
    public static bool IsMentioned(string content, Bot bot)
    {
        var names = new[] { bot.Name }.Concat((bot.Aliases ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return names.Any(name => name.Length > 0
            && Regex.IsMatch(content, $@"(?<!\w)@{Regex.Escape(name)}(?!\w)", RegexOptions.IgnoreCase));
    }

    /// <summary>
    /// Anti-spam: a bot that already sent <see cref="BotBehaviorOptions.MaxRepliesPerMinute"/>
    /// replies in the last minute sits this one out. It counts replies, not
    /// messages: only the first part of a split reply carries the reply link.
    /// </summary>
    private async Task<List<BotVerdict>> RateCapAsync(DecisionRound round, List<BotVerdict> decided, CancellationToken ct)
    {
        var repliers = decided.Where(d => d.Action == BotAction.Reply).Select(d => d.Bot.Id).ToList();
        if (repliers.Count == 0)
            return decided;

        var counts = await round.RepliesLastMinute(repliers, ct);

        return decided.Select(d =>
        {
            if (d.Action != BotAction.Reply || counts.GetValueOrDefault(d.Bot.Id) < _options.MaxRepliesPerMinute)
                return d;
            logger.LogInformation("Bot {Bot}: rate capped ({Count} replies in the last minute)", d.Bot.Name, counts[d.Bot.Id]);
            return WithoutReply(d);
        }).ToList();
    }

    /// <summary>Replies (messages carrying a reply link) each bot sent in the chat in the last minute.</summary>
    private Task<Dictionary<Guid, int>> RepliesLastMinuteAsync(Guid chatId, IReadOnlyCollection<Guid> repliers, CancellationToken ct)
    {
        var oneMinuteAgo = DateTime.UtcNow.AddMinutes(-1);
        return db.Messages
            .Where(m => m.ChatId == chatId && m.SenderBotId != null && repliers.Contains(m.SenderBotId.Value)
                && m.ReplyToId != null && m.CreatedAt >= oneMinuteAgo)
            .GroupBy(m => m.SenderBotId!.Value)
            .Select(g => new { BotId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.BotId, g => g.Count, ct);
    }

    private async Task<DecisionState> BuildStateAsync(Guid chatId, Message message, List<(string Key, Bot Bot)> keyed, CancellationToken ct)
    {
        var chatName = await db.Chats.Where(c => c.Id == chatId).Select(c => c.Name).FirstOrDefaultAsync(ct);

        // What came before this message, not what the other bots are saying
        // about it right now.
        var recent = await db.Messages
            .Where(m => m.ChatId == chatId && m.Id != message.Id && m.CreatedAt <= message.CreatedAt)
            .OrderByDescending(m => m.CreatedAt)
            .Take(HistoryMessages)
            .Include(m => m.SenderUser)
            .Include(m => m.SenderBot)
            .Include(m => m.Attachments)
            .Include(m => m.Sticker)
            .AsNoTracking()
            .ToListAsync(ct);
        recent.Reverse();

        return new DecisionState(
            chatName ?? "",
            recent.Select(Said).ToList(),
            Said(message) with { ReplyTo = message.ReplyTo is { } target ? SenderName(target) : message.StoryAuthorName },
            await FlowAsync(chatId, ct),
            keyed.ToDictionary(k => k.Key, k => new DecisionBot(k.Bot.Name, Persona(k.Bot))));
    }

    /// <summary>
    /// How the chat is flowing right now. Every bot message since the last
    /// person's message counts, including replies still landing in parallel,
    /// so it doubles as the per-person budget for the safety net.
    /// </summary>
    private async Task<DecisionFlow> FlowAsync(Guid chatId, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var lastHuman = await db.Messages
            .Where(m => m.ChatId == chatId && m.SenderUserId != null)
            .MaxAsync(m => (DateTime?)m.CreatedAt, ct);
        var botMessages = await db.Messages
            .CountAsync(m => m.ChatId == chatId && m.SenderBotId != null && (lastHuman == null || m.CreatedAt > lastHuman), ct);
        var seconds = lastHuman is { } at ? (int)Math.Max(0, (now - at).TotalSeconds) : (int?)null;
        return new DecisionFlow(botMessages, seconds, lastHuman >= now - ranking.HumansActiveWindow);
    }

    private static DecisionMessage Said(Message m) =>
        new(SenderName(m), m.SenderBotId is not null, BotPromptBuilder.WithImages(m, maxContentChars: MaxMessageChars));

    /// <summary>A message's text as Jev reads it, cut to the same length wherever it was written.</summary>
    public static string ForJev(string text) => Trim(text, MaxMessageChars);

    /// <summary>The persona Jev decides a bot from, for callers outside a chat.</summary>
    public static string PersonaOf(Bot bot) => Persona(bot);

    private static string SenderName(Message m) =>
        m.SenderUser?.DisplayName is { Length: > 0 } user ? user : m.SenderBot?.Name ?? "Unknown";

    /// <summary>
    /// The short description first, as the summary Jev decides from, then the
    /// start of the character for context. A bot without a description gets
    /// its character alone, and so does an old one whose whole character is
    /// its description.
    /// </summary>
    private static string Persona(Bot bot)
    {
        var character = Trim(BotPromptBuilder.Character(bot), MaxSystemPromptChars);
        if (string.IsNullOrWhiteSpace(bot.Personality) || string.IsNullOrWhiteSpace(bot.SystemPrompt))
            return character;
        return $"{BotPromptBuilder.Summary(bot)} {character}";
    }

    private static string Trim(string? text, int max) =>
        text is null ? string.Empty : text.Length > max ? text[..max] + "..." : text;

    private string Describe(Bot bot, DecisionAnswer? answer) =>
        answer?.Choice is { } choice
            ? $"{bot.Name}={choice} {answer.Probabilities?.GetValueOrDefault(choice) ?? answer.Confidence ?? 0:F2} react {ReactTotal(answer):F2}"
            : $"{bot.Name}=no answer";

    private double ReactTotal(DecisionAnswer answer) =>
        answer.Probabilities?.Where(kv => ranking.Emojis.ContainsKey(kv.Key)).Sum(kv => kv.Value) ?? 0;
}

/// <summary>One decision: what Jev reads and what the rules around it need.</summary>
/// <param name="Place">Where the bots are, as the questions name it: "group chat", "feed thread".</param>
/// <param name="Subject">What is decided, for the logs.</param>
/// <param name="FromBot">The new message is a bot's, so the conversation health may hold the bots back.</param>
/// <param name="Addressed">The bots a person's @mention or reply directs it at; only they may reply.</param>
/// <param name="RepliesLastMinute">How many replies each of the given bots wrote here in the last minute, for the rate cap.</param>
/// <param name="ReactionRoom">How many more bots may react to the message; null for no cap.</param>
public record DecisionRound(
    string Place,
    string Subject,
    DecisionState State,
    bool FromBot,
    IReadOnlySet<Guid> Addressed,
    Func<IReadOnlyCollection<Guid>, CancellationToken, Task<Dictionary<Guid, int>>> RepliesLastMinute,
    int? ReactionRoom = null);

/// <summary>The <c>state</c> Jev reads, in the order it is sent.</summary>
public record DecisionState(
    string Chat,
    List<DecisionMessage> RecentMessages,
    DecisionMessage NewMessage,
    DecisionFlow Flow,
    Dictionary<string, DecisionBot> Bots);

/// <summary>
/// Computed by the code for the <c>conversation_health</c> question.
/// <paramref name="SecondsSinceLastHuman"/> is left out when no person has
/// written in the chat.
/// </summary>
public record DecisionFlow(int BotMessagesSinceLastHuman, int? SecondsSinceLastHuman, bool HumansActive);

/// <param name="ReplyTo">Who the message answers, when it is a reply; left out otherwise.</param>
public record DecisionMessage(string Sender, bool IsBot, string Text, string? ReplyTo = null);

public record DecisionBot(string Name, string Persona);
