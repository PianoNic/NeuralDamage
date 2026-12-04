using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NeuralDamage.Domain;
using NeuralDamage.Infrastructure.Services.Feed;
using NeuralDamage.Infrastructure.Services.Memory;

namespace NeuralDamage.Infrastructure.Services.Music;

/// <summary>
/// Picks the song a bot's post or story plays. The bot names the song it would pick itself, which
/// has to be found on Deezer, since weak models name songs that don't exist; or it takes a number
/// from a shortlist (songs matching the post's words, then the chart). A song a post or story
/// played lately is never picked again, and an answer that is neither gets no song: falling back
/// to the first of the list put the top of the chart on every other post.
/// </summary>
public partial class SongPicker(
    IDeezerClient deezer,
    SongLibrary library,
    IOpenRouterService openRouter,
    FeedPostWriter posts,
    IOptions<MusicOptions> options,
    ILogger<SongPicker> logger)
{
    private readonly MusicOptions _options = options.Value;

    public bool IsEnabled => _options.Enabled;

    /// <summary>Whether this post or story gets a song, from a random number in [0, 1).</summary>
    public bool Wants(double roll) => IsEnabled && roll < _options.BotShare;

    /// <summary>The song for what <paramref name="bot"/> posts, stored; null when there is none to be had.</summary>
    /// <param name="what">What the post or story says and shows.</param>
    public async Task<(Guid SongId, int? Start)?> PickAsync(Bot bot, string what, CancellationToken ct = default)
    {
        var played = await library.PlayedSinceAsync(DateTime.UtcNow - _options.RepeatAfter, ct);
        var shortlist = (await ShortlistAsync(what, ct, spare: played.Count))
            .Where(t => !played.Contains(t.Id))
            .Take(Math.Max(1, _options.ShortlistSize))
            .ToList();

        var reply = await BotResponseOrchestrator.GenerateAsync(openRouter, bot.Name, posts.ModelFor(bot), Math.Min(bot.Temperature, 1.0),
            BotPromptBuilder.Character(bot), [new ChatMessage("user", Ask(what, shortlist))], logger, ct);
        var (index, named) = ParseAnswer(reply, shortlist.Count);
        if (index == 0)
            return null;

        var track = index is { } i ? shortlist[i - 1] : null;
        if (track is null && named is { } song)
        {
            // Asked for "Artist - Title", models still write the title first now and then.
            var found = await deezer.SearchAsync($"{song.Artist} {song.Title}", 5, ct);
            track = Matching(found, song.Artist, song.Title) ?? Matching(found, song.Title, song.Artist);
        }
        if (track is null || played.Contains(track.Id))
        {
            logger.LogInformation("Bot {BotName} named no song Deezer has, or one played lately: {Reply}", bot.Name, reply);
            return null;
        }

        if (await library.AddAsync(track.Id, wantFull: false, ct) is not { } stored)
            return null;
        logger.LogInformation("Bot {BotName} picked {Title} by {Artist}", bot.Name, stored.Title, stored.Artist);
        return await library.UseAsync(stored.Id, null, ct);
    }

    /// <summary>
    /// The songs a bot picks from: Deezer's best matches for the post's words, then what is popular
    /// now, each only once, at most <see cref="MusicOptions.ShortlistSize"/>.
    /// </summary>
    /// <param name="spare">Ask for this many more (up to 20), for the caller to leave out the ones played lately.</param>
    public async Task<List<DeezerTrack>> ShortlistAsync(string what, CancellationToken ct = default, int spare = 0)
    {
        var size = Math.Max(1, _options.ShortlistSize) + Math.Clamp(spare, 0, 20);
        var matching = Keywords(what) is { Length: > 0 } words ? await deezer.SearchAsync(words, size, ct) : [];
        var chart = await deezer.ChartAsync(size, ct);
        return matching.Take((size + 1) / 2).Concat(chart).Concat(matching.Skip((size + 1) / 2))
            .DistinctBy(t => t.Id)
            .Take(size)
            .ToList();
    }

    /// <summary>What the bot is asked.</summary>
    public static string Ask(string what, IReadOnlyList<DeezerTrack> shortlist)
    {
        var songs = string.Join("\n", shortlist.Select((t, i) => $"{i + 1}. {t.Title} - {t.Artist}"));
        return $"""
            You're adding a song to this, which you're about to post:
            {what.Trim()}

            Name the song you'd really put on it: a real song that fits the post and your own taste, the music you'd actually listen to, as "Artist - Title". Not just whatever is in the charts.

            Or one of these, by its number:
            {songs}

            Answer 0 for no song. Only the song or the number, nothing else.
            """;
    }

    /// <summary>The bot's answer: a number from the list (0 for no song), or a song it named.</summary>
    public static (int? Index, (string Artist, string Title)? Named) ParseAnswer(string? reply, int count)
    {
        var text = (reply ?? "").Trim().Trim('"', '\'', '*', '.', ' ');
        if (text.Length == 0)
            return (null, null);
        if (LeadingNumber().Match(text) is { Success: true } number && int.TryParse(number.Groups[1].Value, out var n) && n >= 0 && n <= count)
            return (n, null);
        var line = text.Split('\n', StringSplitOptions.RemoveEmptyEntries)[0].Trim().Trim('"', '*');
        // Models write "-", "–" or "—" between the two, and quote the title.
        if (SongDash().Match(line) is not { Success: true } dash || dash.Index == 0 || dash.Index + dash.Length >= line.Length)
            return (null, null);
        return (null, (line[..dash.Index].Trim().Trim('"', '“', '”'), line[(dash.Index + dash.Length)..].Trim().Trim('"', '“', '”')));
    }

    /// <summary>The first result that really is the song named: its artist and title both match.</summary>
    public static DeezerTrack? Matching(IReadOnlyList<DeezerTrack> results, string artist, string title)
    {
        return results.FirstOrDefault(t => Same(t.Artist, artist) && Same(t.Title, title));

        // Mostly the same words; a name too short to have any must be the same name.
        static bool Same(string found, string named)
        {
            var words = BotMemories.Words(named);
            return words.Count == 0
                ? string.Equals(found.Trim(), named.Trim(), StringComparison.OrdinalIgnoreCase)
                : BotMemories.Overlap(BotMemories.Words(found), words) >= 0.5;
        }
    }

    /// <summary>A few telling words from the post, longest first, for the search.</summary>
    public static string Keywords(string what) =>
        string.Join(' ', BotMemories.Words(what).Where(w => w.Length >= 4 && !w.All(char.IsDigit)).OrderByDescending(w => w.Length).Take(3));

    [GeneratedRegex(@"\s[-–—]\s")]
    private static partial Regex SongDash();

    [GeneratedRegex(@"^#?\s*(\d{1,2})\b")]
    private static partial Regex LeadingNumber();
}
