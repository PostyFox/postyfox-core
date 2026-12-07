using System.Text;
using System.Text.RegularExpressions;
using PostyFox.Application.Abstractions;
using PostyFox.Application.Connectors;

namespace PostyFox.Application.Templating;

/// <summary>
/// Template engine supporting <c>{variable}</c> substitution, <c>{if var}...{/if}</c>
/// (and optional <c>{else}</c>) conditionals, and per-platform formatting of a
/// markdown body (Telegram HTML, Discord/plain markdown).
/// </summary>
public sealed partial class TemplateEngine : ITemplateEngine
{
    public string Substitute(string body, IReadOnlyDictionary<string, string> variables)
    {
        if (string.IsNullOrEmpty(body)) return string.Empty;

        // Conditionals first: {if name}...{else}...{/if}
        var conditioned = ConditionalRegex().Replace(body, m =>
        {
            var name = m.Groups["name"].Value.Trim();
            var whenTrue = m.Groups["true"].Value;
            var whenFalse = m.Groups["false"].Success ? m.Groups["false"].Value : string.Empty;
            var present = variables.TryGetValue(name, out var v) && !string.IsNullOrWhiteSpace(v);
            return present ? whenTrue : whenFalse;
        });

        // Then variable substitution: {name}
        var result = VariableRegex().Replace(conditioned, m =>
        {
            var name = m.Groups["name"].Value.Trim();
            return variables.TryGetValue(name, out var v) ? v : string.Empty;
        });

        return result;
    }

    public RenderedPost Render(RenderRequest request)
    {
        // Text-template tokens resolve first (before variables, tag interpolation or platform
        // formatting) so the character-limit budget below is computed against the final text. This
        // regex runs exactly once, so a resolved value can never reference (or cycle through) another
        // template; it is otherwise spliced in like any other author text, so a stray {variable} left
        // inside one still gets substituted normally by the passes below, same as anywhere else in
        // the post.
        var rawTitle = SubstituteTextTemplates(request.Title, request.TextTemplateValues);
        var rawBody = SubstituteTextTemplates(request.MarkdownBody, request.TextTemplateValues);

        var title = string.IsNullOrEmpty(rawTitle) ? null : Substitute(rawTitle, request.Variables);
        var tags = request.IncludeTags ? request.Tags : [];

        var advertisingLine = request.IncludeAdvertisingLine ? AdvertisingLineFor(request.Platform) : null;
        var advertisingCost = advertisingLine is null
            ? 0
            : ContentLength(request.Platform, advertisingLine) + AdvertisingSeparator.Length;

        if (request.SplitIntoThread && request.MaxContentLength is { } threadCap
            && ContentLength(request.Platform, Substitute(rawBody, WithTagsVariable(request.Variables, string.Empty))) > threadCap)
            return RenderThread(request, title, rawBody, tags, advertisingLine, advertisingCost, threadCap);

        // Left off rather than pushing an otherwise acceptable post over the platform's cap.
        if (advertisingLine is not null && request.MaxContentLength is { } cap)
        {
            var authored = Substitute(rawBody, WithTagsVariable(request.Variables, string.Empty));
            if (ContentLength(request.Platform, authored) + advertisingCost > cap)
            {
                advertisingLine = null;
                advertisingCost = 0;
            }
        }

        int tagsOmitted;
        IReadOnlyList<string> deliveredTags;
        string bodyWithTags;
        if (request.SupportsTags)
        {
            // Native tags field: the platform takes tags separately, so a stray {tags} token in the
            // body is just removed rather than left as literal text.
            deliveredTags = tags;
            tagsOmitted = 0;
            var vars = WithTagsVariable(request.Variables, string.Empty);
            bodyWithTags = Substitute(rawBody, vars);
        }
        else
        {
            // No native tags field: tags can only reach this platform woven into the text, at an
            // author-placed {tags} token or, failing that, appended to the end.
            deliveredTags = [];
            (bodyWithTags, tagsOmitted) = InterpolateTags(
                request.Platform, rawBody, request.Variables, tags, request.MaxContentLength - advertisingCost);
        }

        if (advertisingLine is not null)
            bodyWithTags = bodyWithTags.Length == 0 ? advertisingLine : bodyWithTags + AdvertisingSeparator + advertisingLine;

        var body = FormatForPlatform(request.Platform, bodyWithTags);
        return new RenderedPost(title, body, deliveredTags, request.Media, request.Rating, tagsOmitted);
    }

    private const string AdvertisingSeparator = "\n\n";
    private const string AdvertisingUrl = "https://postyfox.com";

    /// <summary>
    /// Telegram and Discord render markdown links (Telegram via <see cref="FormatForPlatform"/>), and
    /// the Bluesky connector turns them into link facets; every other platform receives the text
    /// as-is, so a bare URL (which they auto-link) beats literal markdown syntax.
    /// </summary>
    private static string AdvertisingLineFor(string platform) => platform.ToLowerInvariant() switch
    {
        "telegram" or "discordwh" or "bluesky" => $"Sent using [PostyFox]({AdvertisingUrl})",
        _ => $"Sent using PostyFox {AdvertisingUrl}"
    };

    /// <summary>
    /// Replaces every <c>{{tt:name}}</c> token with its resolved per-target value (already picked by
    /// the caller, see <see cref="RenderRequest.TextTemplateValues"/>), case-insensitively. An
    /// unrecognised name resolves to an empty string rather than leaving the raw token in the post.
    /// </summary>
    private static string SubstituteTextTemplates(string? body, IReadOnlyDictionary<string, string>? values)
    {
        if (string.IsNullOrEmpty(body)) return body ?? string.Empty;

        var lookup = new Dictionary<string, string>(
            values ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase);
        return TextTemplateRegex().Replace(body, m =>
            lookup.TryGetValue(m.Groups["name"].Value, out var v) ? v : string.Empty);
    }

    /// <summary>
    /// Weaves formatted <c>#hashtag</c>s into a body for a platform with no native tags field. If the
    /// template contains a <c>{tags}</c> token, the hashtag line replaces it in place; otherwise it is
    /// appended after a blank line (matching the historical Fediverse behaviour). Tags are dropped
    /// from the end, one at a time, until the result fits <paramref name="maxContentLength"/> (no
    /// trimming when null: most platforms only report a cap live, at delivery time).
    /// </summary>
    private (string Body, int TagsOmitted) InterpolateTags(
        string platform,
        string markdownBody,
        IReadOnlyDictionary<string, string> variables,
        IReadOnlyList<string> tags,
        int? maxContentLength)
    {
        var hasPlaceholder = TagsPlaceholderRegex().IsMatch(markdownBody);
        var baseVars = WithTagsVariable(variables, string.Empty);
        var baseBody = Substitute(markdownBody, baseVars);

        var hashtags = Hashtags(tags);
        if (hashtags.Count == 0) return (baseBody, 0);

        // Room available for the hashtag line: the whole budget minus whatever the body already
        // takes (the {tags} token contributes nothing to baseBody, having been substituted away; the
        // fallback append costs an extra blank-line separator).
        var separatorLength = hasPlaceholder ? 0 : "\n\n".Length;
        int? available = maxContentLength is { } max ? Math.Max(0, max - ContentLength(platform, baseBody) - separatorLength) : null;

        var (tagLine, tagsOmitted) = FitTagLine(hashtags, available);
        if (tagLine.Length == 0) return (baseBody, tagsOmitted);

        var body = hasPlaceholder
            ? Substitute(markdownBody, WithTagsVariable(variables, tagLine))
            : $"{baseBody}\n\n{tagLine}";
        return (body, tagsOmitted);
    }

    private static List<string> Hashtags(IReadOnlyList<string> tags) =>
        tags.Select(FormatHashtag).Where(t => t.Length > 0).ToList();

    /// <summary>The hashtags that fit in <paramref name="room"/> (all of them when null), in order, space-separated.</summary>
    private static (string Line, int Omitted) FitTagLine(List<string> hashtags, int? room)
    {
        var included = new List<string>();
        var length = 0;
        foreach (var tag in hashtags)
        {
            var addedLength = tag.Length + (included.Count > 0 ? 1 : 0); // leading space between tags
            if (room is { } r && length + addedLength > r) break;
            included.Add(tag);
            length += addedLength;
        }
        return (string.Join(' ', included), hashtags.Count - included.Count);
    }

    // Stands in for an author-placed {tags} token while a thread is split; counts as no characters.
    private const string TagsMarker = "";

    /// <summary>
    /// Renders a body over <paramref name="cap"/> as a thread (see <see cref="RenderRequest.SplitIntoThread"/>).
    /// The authored text alone decides how many parts there are. Woven hashtags then go in the part that
    /// held the <c>{tags}</c> token (else the last part), trimmed to what fits there, and the advertising
    /// line goes on the last part only if it fits after the authored text, as on a single post.
    /// </summary>
    private RenderedPost RenderThread(
        RenderRequest request, string? title, string rawBody, IReadOnlyList<string> tags,
        string? advertisingLine, int advertisingCost, int cap)
    {
        var platform = request.Platform;
        var hashtags = request.SupportsTags ? [] : Hashtags(tags);
        var marked = Substitute(rawBody, WithTagsVariable(request.Variables, hashtags.Count > 0 ? TagsMarker : string.Empty));
        int Length(string text) => ContentLength(platform, text.Replace(TagsMarker, string.Empty));

        var parts = SplitIntoParts(marked.Trim(), cap, Length);
        var last = parts.Count - 1;

        if (advertisingLine is not null && Length(parts[last]) + advertisingCost > cap)
        {
            advertisingLine = null;
            advertisingCost = 0;
        }

        var tagsOmitted = 0;
        if (hashtags.Count > 0)
        {
            var at = parts.FindIndex(p => p.Contains(TagsMarker));
            var placeholder = at >= 0;
            if (!placeholder) at = last;
            var room = cap - Length(parts[at]) - (placeholder ? 0 : "\n\n".Length) - (at == last ? advertisingCost : 0);
            (var tagLine, tagsOmitted) = FitTagLine(hashtags, Math.Max(0, room));

            if (placeholder)
            {
                var index = parts[at].IndexOf(TagsMarker, StringComparison.Ordinal);
                parts[at] = parts[at][..index] + tagLine + parts[at][(index + TagsMarker.Length)..];
            }
            for (var i = 0; i < parts.Count; i++)
                parts[i] = parts[i].Replace(TagsMarker, string.Empty).TrimEnd();
            if (!placeholder && tagLine.Length > 0)
                parts[at] = $"{parts[at]}\n\n{tagLine}";
        }

        if (advertisingLine is not null)
            parts[last] = parts[last] + AdvertisingSeparator + advertisingLine;

        var formatted = parts.Select(p => FormatForPlatform(platform, p)).ToList();
        var deliveredTags = request.SupportsTags ? tags : [];
        return new RenderedPost(title, formatted[0], deliveredTags, request.Media, request.Rating, tagsOmitted,
            formatted.Skip(1).ToList());
    }

    /// <summary>
    /// Cuts <paramref name="text"/> into parts of at most <paramref name="cap"/> as <paramref name="length"/>
    /// counts them, filling each part as far as a natural break allows. Breaks are preferred in this order:
    /// a blank line, a line break, the end of a sentence, then any space; a weaker break is used when
    /// the stronger ones would leave the part under half full. A markdown link is never cut. Only a
    /// single word longer than the cap is split mid-word.
    /// </summary>
    private static List<string> SplitIntoParts(string text, int cap, Func<string, int> length)
    {
        var parts = new List<string>();
        var rest = text;
        while (length(rest) > cap)
        {
            var cut = BreakPoint(rest, cap, length);
            parts.Add(rest[..cut].TrimEnd());
            rest = rest[cut..].TrimStart();
        }
        if (rest.Length > 0)
        {
            // Nothing visible left (only a {tags} marker): keep it with the previous part.
            if (length(rest) == 0 && parts.Count > 0) parts[^1] = $"{parts[^1]}\n\n{rest}";
            else parts.Add(rest);
        }
        return parts;
    }

    private static int BreakPoint(string text, int cap, Func<string, int> length)
    {
        var links = LinkRegex().Matches(text).Select(m => (m.Index, End: m.Index + m.Length)).ToList();
        bool InsideLink(int at) => links.Any(l => at > l.Index && at < l.End);

        // Candidate cut positions (exclusive end of the part) by strength, strongest first.
        var levels = new[]
        {
            ParagraphBreakRegex().Matches(text).Select(m => m.Index),
            LineBreakRegex().Matches(text).Select(m => m.Index),
            SentenceEndRegex().Matches(text).Select(m => m.Index + m.Length),
            WhitespaceRegex().Matches(text).Select(m => m.Index),
        };

        int? fallback = null;
        foreach (var level in levels)
        {
            var best = level
                .Where(at => at > 0 && !InsideLink(at) && length(text[..at].TrimEnd()) <= cap)
                .DefaultIfEmpty(-1)
                .Max();
            if (best <= 0) continue;
            if (length(text[..best].TrimEnd()) * 2 >= cap) return best;
            fallback = Math.Max(fallback ?? 0, best);
        }
        if (fallback is { } at) return at;

        // One word longer than the cap: cut it as late as fits, never between a surrogate pair.
        var cut = 1;
        while (cut < text.Length && length(text[..(cut + 1)]) <= cap) cut++;
        if (char.IsHighSurrogate(text[cut - 1]) && cut > 1) cut--;
        return cut;
    }

    /// <summary>Formats a single author tag as <c>#tag</c>, replacing internal whitespace with `_`.</summary>
    private static string FormatHashtag(string tag)
    {
        var trimmed = WhitespaceRegex().Replace(tag.Trim(), "_");
        if (trimmed.Length == 0) return string.Empty;
        return trimmed.StartsWith('#') ? trimmed : $"#{trimmed}";
    }

    private static Dictionary<string, string> WithTagsVariable(IReadOnlyDictionary<string, string> variables, string tags)
    {
        var vars = new Dictionary<string, string>(variables) { ["tags"] = tags };
        return vars;
    }

    /// <summary>
    /// Length of <paramref name="markdown"/> as the platform counts it against its cap. The Bluesky
    /// connector turns markdown links and bold into facets over the visible text (see
    /// bluesky-richtext.ts), so only that text counts there; everywhere else the text is delivered
    /// (and counted) as written.
    /// </summary>
    private static int ContentLength(string platform, string markdown) => platform.ToLowerInvariant() switch
    {
        "bluesky" => BlueskyMarkdownRegex().Replace(markdown, m => m.Groups["text"].Success
            ? m.Groups["text"].Value
            : m.Groups["bold"].Value).Length,
        _ => markdown.Length
    };

    private static string FormatForPlatform(string platform, string markdown) => platform.ToLowerInvariant() switch
    {
        "telegram" => MarkdownToTelegramHtml(markdown),
        _ => markdown // Discord/webhook and default consume markdown natively
    };

    private static string MarkdownToTelegramHtml(string markdown)
    {
        var sb = new StringBuilder(markdown);
        // Links [text](url) -> <a href="url">text</a>
        var linked = LinkRegex().Replace(sb.ToString(), "<a href=\"${url}\">${text}</a>");
        // Bold **text** -> <b>text</b>
        linked = BoldRegex().Replace(linked, "<b>${t}</b>");
        // Italic *text* -> <i>text</i>
        linked = ItalicRegex().Replace(linked, "<i>${t}</i>");
        return linked;
    }

    [GeneratedRegex(@"\{if\s+(?<name>[A-Za-z0-9_]+)\}(?<true>.*?)(?:\{else\}(?<false>.*?))?\{/if\}", RegexOptions.Singleline)]
    private static partial Regex ConditionalRegex();

    [GeneratedRegex(@"\{(?<name>[A-Za-z0-9_]+)\}")]
    private static partial Regex VariableRegex();

    // Deliberately distinct (double braces + "tt:" prefix) from VariableRegex's single-brace {name},
    // so an author's own {variable} tokens and text-template references can never collide. Keep the
    // character class in sync with TextTemplateService's name validation.
    [GeneratedRegex(@"\{\{tt:(?<name>[A-Za-z0-9_-]+)\}\}")]
    private static partial Regex TextTemplateRegex();

    [GeneratedRegex(@"\[(?<text>[^\]]+)\]\((?<url>[^)]+)\)")]
    private static partial Regex LinkRegex();

    // Keep in step with MARKDOWN_REGEX in connectors-node/src/connectors/bluesky-richtext.ts.
    [GeneratedRegex(@"\[(?<text>[^\]\n]+)\]\((?<url>https?://[^\s()]+(?:\([^\s()]*\)[^\s()]*)*)\)|\*\*(?<bold>[^*\n]+)\*\*")]
    private static partial Regex BlueskyMarkdownRegex();

    [GeneratedRegex(@"\*\*(?<t>[^*]+)\*\*")]
    private static partial Regex BoldRegex();

    [GeneratedRegex(@"(?<!\*)\*(?<t>[^*]+)\*(?!\*)")]
    private static partial Regex ItalicRegex();

    [GeneratedRegex(@"\{tags\}")]
    private static partial Regex TagsPlaceholderRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"\n[ \t]*\n")]
    private static partial Regex ParagraphBreakRegex();

    [GeneratedRegex(@"\n")]
    private static partial Regex LineBreakRegex();

    // Sentence-ending punctuation, with any closing quotes or brackets, followed by whitespace.
    [GeneratedRegex(@"[.!?…][""'”’)\]]*(?=\s)")]
    private static partial Regex SentenceEndRegex();
}
