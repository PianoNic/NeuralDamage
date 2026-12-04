using Microsoft.Extensions.Configuration;

namespace NeuralDamage.Infrastructure.Services.BotDecision;

/// <summary>
/// Settings for Jev, which decides what every bot does with a message, read
/// from the <c>BotRanking</c> section. Everything but the key has a default,
/// and the key falls back to the OpenRouter key because the Decisions API sits
/// on the same account.
/// </summary>
public record BotRankingOptions
{
    public const string DefaultEndpoint = "https://openrouter.ai/api/alpha/decisions";
    public const string DefaultModel = "~typesafe/jev-latest";

    /// <summary>The emoji each react option puts on the message.</summary>
    public static readonly IReadOnlyDictionary<string, string> DefaultEmojis = new Dictionary<string, string>
    {
        [BotDecisionEngine.ReactLaugh] = "😂",
        [BotDecisionEngine.ReactLove] = "❤️",
        [BotDecisionEngine.ReactWow] = "😮",
        [BotDecisionEngine.ReactThumbs] = "👍",
        [BotDecisionEngine.ReactDead] = "💀",
        [BotDecisionEngine.ReactFire] = "🔥",
        [BotDecisionEngine.ReactSob] = "😭",
    };

    public string Endpoint { get; init; } = DefaultEndpoint;
    public string Model { get; init; } = DefaultModel;
    public string? ApiKey { get; init; }

    /// <summary>Lowest probability of <c>reply</c>, when Jev chose it, for the bot to write.</summary>
    public double ReplyThreshold { get; init; } = 0.6;

    /// <summary>Lowest probability of all the react options together for a bot that doesn't reply to react.</summary>
    public double ReactThreshold { get; init; } = 0.5;

    /// <summary>
    /// Lowest probability of all the react options together for a bot that
    /// replies to also react. A reply clears <see cref="ReplyThreshold"/>, so
    /// this sits below what is left of the probability.
    /// </summary>
    public double ReplyAndReactThreshold { get; init; } = 0.3;

    /// <summary>Most bot reactions on one message, counting the ones already there; the likeliest react.</summary>
    public int MaxReactionsPerMessage { get; init; } = 3;

    /// <summary>
    /// Safety cap on how many bots reply to one message, the likeliest first.
    /// It guards cost in chats with many bots; normal use never reaches it.
    /// </summary>
    public int MaxReplies { get; init; } = 5;

    /// <summary>
    /// In a chat, how much higher the reply probability has to be for each bot
    /// already answering the same message: at 0.2 a second bot needs 0.8, a
    /// third 1.0. Zero lets every bot over <see cref="ReplyThreshold"/> answer.
    /// </summary>
    public double CrowdStep { get; init; } = 0.2;

    /// <summary>
    /// In a chat, the chance that each bot past the first who is keen enough
    /// to answer the same message really joins in, so one answer is the norm
    /// and two the exception. 1 leaves it to <see cref="CrowdStep"/> alone.
    /// </summary>
    public double CrowdJoinChance { get; init; } = 0.35;

    /// <summary>
    /// Taken off a bot's reply probability for each of its messages among the
    /// last few Jev reads, so the loudest character doesn't answer everything.
    /// A bot a person addressed is never held back.
    /// </summary>
    public double TalkativePenalty { get; init; } = 0.05;

    /// <summary>Lowest probability of <c>sticker</c>, when Jev chose it, for the bot to answer with a sticker alone.</summary>
    public double StickerThreshold { get; init; } = 0.35;

    /// <summary>
    /// From this conversation health score (0 healthy, 2 spiralling) the bots
    /// hold back when answering each other: only <see cref="CautiousMaxReplies"/>
    /// of them, and only at <see cref="CautiousReplyThreshold"/> or above.
    /// </summary>
    public double CautiousHealth { get; init; } = 1.0;

    /// <summary>From this conversation health score bots stop answering each other and only react.</summary>
    public double SilentHealth { get; init; } = 1.6;

    public double CautiousReplyThreshold { get; init; } = 0.85;
    public int CautiousMaxReplies { get; init; } = 1;

    /// <summary>A person who wrote within this long counts as active in the chat, for Jev's <c>flow</c>.</summary>
    public TimeSpan HumansActiveWindow { get; init; } = TimeSpan.FromMinutes(5);

    public IReadOnlyDictionary<string, string> Emojis { get; init; } = DefaultEmojis;

    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(5);

    public static BotRankingOptions FromConfiguration(IConfiguration configuration)
    {
        var section = configuration.GetSection("BotRanking");
        var defaults = new BotRankingOptions();

        // Only the react options in the question can be changed.
        var emojis = DefaultEmojis.ToDictionary(e => e.Key, e => NullIfBlank(section[$"Emojis:{e.Key}"]) ?? e.Value);

        return new BotRankingOptions
        {
            Endpoint = NullIfBlank(section["Endpoint"]) ?? DefaultEndpoint,
            Model = NullIfBlank(section["Model"]) ?? DefaultModel,
            ApiKey = NullIfBlank(section["ApiKey"]) ?? NullIfBlank(configuration["OpenRouter:ApiKey"]),
            ReplyThreshold = section.GetValue<double?>("ReplyThreshold") ?? defaults.ReplyThreshold,
            ReactThreshold = section.GetValue<double?>("ReactThreshold") ?? defaults.ReactThreshold,
            ReplyAndReactThreshold = section.GetValue<double?>("ReplyAndReactThreshold") ?? defaults.ReplyAndReactThreshold,
            MaxReactionsPerMessage = section.GetValue<int?>("MaxReactionsPerMessage") ?? defaults.MaxReactionsPerMessage,
            MaxReplies = section.GetValue<int?>("MaxReplies") ?? defaults.MaxReplies,
            CrowdStep = section.GetValue<double?>("CrowdStep") ?? defaults.CrowdStep,
            CrowdJoinChance = section.GetValue<double?>("CrowdJoinChance") ?? defaults.CrowdJoinChance,
            TalkativePenalty = section.GetValue<double?>("TalkativePenalty") ?? defaults.TalkativePenalty,
            StickerThreshold = section.GetValue<double?>("StickerThreshold") ?? defaults.StickerThreshold,
            CautiousHealth = section.GetValue<double?>("CautiousHealth") ?? defaults.CautiousHealth,
            SilentHealth = section.GetValue<double?>("SilentHealth") ?? defaults.SilentHealth,
            CautiousReplyThreshold = section.GetValue<double?>("CautiousReplyThreshold") ?? defaults.CautiousReplyThreshold,
            CautiousMaxReplies = section.GetValue<int?>("CautiousMaxReplies") ?? defaults.CautiousMaxReplies,
            HumansActiveWindow = section.GetValue<double?>("HumansActiveMinutes") is { } minutes ? TimeSpan.FromMinutes(minutes) : defaults.HumansActiveWindow,
            Emojis = emojis,
            Timeout = section.GetValue<double?>("TimeoutSeconds") is { } seconds ? TimeSpan.FromSeconds(seconds) : defaults.Timeout,
        };
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
