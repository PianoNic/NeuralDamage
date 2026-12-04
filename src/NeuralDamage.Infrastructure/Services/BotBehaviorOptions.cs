namespace NeuralDamage.Infrastructure.Services;

/// <summary>
/// Knobs for how bots take part in a chat, bound from the "Bots" section.
/// </summary>
public class BotBehaviorOptions
{
    public const string SectionName = "Bots";

    /// <summary>
    /// Anti-spam: a bot that has already sent this many replies in the last
    /// minute sits the next message out, however it was addressed.
    /// </summary>
    public int MaxRepliesPerMinute { get; set; } = 4;

    /// <summary>
    /// How many bot-to-bot hops can follow a person's message before the bots
    /// wait for a person again.
    /// </summary>
    public int MaxBotChainDepth { get; set; } = 4;

    /// <summary>Whether bots may decide to text someone in a group chat directly, in their direct chat.</summary>
    public bool DirectMessages { get; set; } = true;

    /// <summary>A bot texts the same person directly at most once in this long.</summary>
    public TimeSpan DirectMessageCooldown { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Safety net for when Jev is wrong or down: after this many bot messages
    /// since a person last wrote, across every hop, no bot replies until a
    /// person writes again. Jev's conversation health should stop a chain
    /// well before it.
    /// </summary>
    public int MaxBotMessagesPerPersonMessage { get; set; } = 8;

    /// <summary>
    /// A pause before typing starts, as if reading the message first. Each
    /// replying bot draws its own, so they do not all start typing at once.
    /// </summary>
    public TimeSpan ReadDelayMin { get; set; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan ReadDelayMax { get; set; } = TimeSpan.FromMilliseconds(2500);

    /// <summary>
    /// The pause before a bot answers another bot, instead of the read delay:
    /// people don't fire back within a second, and bots that did filled the
    /// chat with text faster than anyone could read it.
    /// </summary>
    public TimeSpan BotTurnDelayMin { get; set; } = TimeSpan.FromSeconds(2);
    public TimeSpan BotTurnDelayMax { get; set; } = TimeSpan.FromSeconds(6);

    /// <summary>
    /// How fast a bot "reads" what it answers: the pause before it starts
    /// grows with the message, up to <see cref="ReadingMax"/>, on top of the
    /// pause above.
    /// </summary>
    public double ReadingCharsPerSecond { get; set; } = 25;
    public TimeSpan ReadingMax { get; set; } = TimeSpan.FromSeconds(8);

    /// <summary>How long a person would take to read <paramref name="length"/> characters.</summary>
    public TimeSpan ReadingTime(int length)
    {
        var reading = TimeSpan.FromSeconds(ReadingCharsPerSecond > 0 ? length / ReadingCharsPerSecond : 0);
        return reading > ReadingMax ? ReadingMax : reading;
    }

    /// <summary>
    /// How fast a bot "types". A reply shows the typing indicator for about as
    /// long as a person would need to write it, within these bounds; time
    /// spent generating counts towards it.
    /// </summary>
    public double TypingCharsPerSecond { get; set; } = 8;
    public TimeSpan TypingMin { get; set; } = TimeSpan.FromSeconds(1);
    public TimeSpan TypingMax { get; set; } = TimeSpan.FromSeconds(12);

    /// <summary>
    /// BotTyping is re-sent this often while a bot works; the client expires
    /// an indicator a few seconds after the last one. Zero sends it once.
    /// </summary>
    public TimeSpan TypingHeartbeat { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>A reply split on blank lines becomes at most this many messages.</summary>
    public int MaxReplyParts { get; set; } = 2;

    /// <summary>
    /// Reactions land a moment after the message, not the instant it arrives;
    /// each reacting bot draws its own.
    /// </summary>
    public TimeSpan ReactionDelayMin { get; set; } = TimeSpan.FromSeconds(1);
    public TimeSpan ReactionDelayMax { get; set; } = TimeSpan.FromSeconds(4);

    /// <summary>A random duration in [min, max].</summary>
    internal static TimeSpan Between(TimeSpan min, TimeSpan max) =>
        max <= min ? min : min + (max - min) * Random.Shared.NextDouble();

    /// <summary>How long a person would take to type <paramref name="length"/> characters.</summary>
    public TimeSpan TypingTime(int length)
    {
        var seconds = TypingCharsPerSecond > 0 ? length / TypingCharsPerSecond : 0;
        var typing = TimeSpan.FromSeconds(seconds);
        return typing < TypingMin ? TypingMin : typing > TypingMax ? TypingMax : typing;
    }
}
