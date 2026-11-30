using System.Globalization;
using System.Text;

namespace Navigator.Core.Search;

/// <summary>
/// A search box text split into what to look for in names and the filters that narrow the results. Produced by
/// <see cref="SearchSyntax.Parse"/>; <see cref="SearchSyntax.Apply"/> turns it into a <see cref="SearchQuery"/>.
/// </summary>
public sealed record ParsedSearch
{
    public static readonly ParsedSearch Empty = new();

    /// <summary>Words and quoted phrases that must all appear in the name (a term with * or ? is a whole-name pattern).</summary>
    public IReadOnlyList<string> Terms { get; init; } = [];

    /// <summary>The terms written back as a name filter ("annual report", quoted phrases kept quoted).</summary>
    public string NameText { get; init; } = string.Empty;

    public SearchItemKind Kind { get; init; } = SearchItemKind.Any;

    /// <summary>Allowed extensions with the dot (from <c>ext:</c> or a <c>kind:</c> category); empty = any.</summary>
    public IReadOnlySet<string> Extensions { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public long? MinSize { get; init; }

    public long? MaxSize { get; init; }

    /// <summary>Inclusive lower bound of the last-modified time.</summary>
    public DateTime? ModifiedAfterUtc { get; init; }

    /// <summary>Inclusive upper bound of the last-modified time.</summary>
    public DateTime? ModifiedBeforeUtc { get; init; }

    /// <summary>Text required inside files (<c>content:</c>); null when not asked for explicitly.</summary>
    public string? ContentText { get; init; }

    public bool HasFilters => Kind != SearchItemKind.Any || Extensions.Count > 0 || MinSize is not null || MaxSize is not null
        || ModifiedAfterUtc is not null || ModifiedBeforeUtc is not null || ContentText is not null;

    public bool IsEmpty => Terms.Count == 0 && !HasFilters;
}

/// <summary>
/// Explorer-style search syntax (a subset of Windows' Advanced Query Syntax). Free words must all appear in the name;
/// <c>"quoted text"</c> is one phrase; <c>*</c> and <c>?</c> make a whole-name pattern. Filters:
/// <list type="bullet">
/// <item><c>kind:</c> folder, file, picture, video, music, document, archive, program (plurals and synonyms accepted).</item>
/// <item><c>ext:</c> / <c>type:</c> one or more extensions: <c>ext:jpg,png</c>.</item>
/// <item><c>size:</c> <c>&gt;10MB</c>, <c>&lt;=1KB</c>, <c>1MB..1GB</c>, or Explorer's buckets empty, tiny, small, medium,
/// large, huge, gigantic (the same limits as grouping by size).</item>
/// <item><c>modified:</c> / <c>datemodified:</c> / <c>date:</c> today, yesterday, thisweek, lastweek, thismonth, lastmonth,
/// thisyear, lastyear, a date (2025-03-01), a month (2025-03), a year (2025), with &gt; &lt; &gt;= &lt;= or a..b ranges.</item>
/// <item><c>content:</c> text that must appear inside files.</item>
/// </list>
/// A filter whose value cannot be understood is searched as a plain word, so a mistyped filter finds nothing instead of
/// silently widening the search. Parsing allocates little and never touches the disk.
/// </summary>
public static class SearchSyntax
{
    private const long Kb = 1024, Mb = Kb * 1024, Gb = Mb * 1024, Tb = Gb * 1024;

    /// <summary>Canonical filter names and their aliases.</summary>
    private static readonly Dictionary<string, string> Keys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["kind"] = "kind",
        ["ext"] = "ext",
        ["type"] = "ext",
        ["extension"] = "ext",
        ["size"] = "size",
        ["modified"] = "modified",
        ["datemodified"] = "modified",
        ["date"] = "modified",
        ["content"] = "content",
        ["contents"] = "content",
    };

    /// <summary>Kind words and the category they mean ("folder"/"file" are item kinds, the rest extension categories).</summary>
    private static readonly Dictionary<string, string> Kinds = new(StringComparer.OrdinalIgnoreCase)
    {
        ["folder"] = "folder", ["folders"] = "folder", ["directory"] = "folder",
        ["file"] = "file", ["files"] = "file",
        ["picture"] = "picture", ["pictures"] = "picture", ["image"] = "picture", ["images"] = "picture", ["photo"] = "picture", ["photos"] = "picture",
        ["video"] = "video", ["videos"] = "video", ["movie"] = "video", ["movies"] = "video",
        ["music"] = "music", ["audio"] = "music", ["song"] = "music", ["songs"] = "music",
        ["document"] = "document", ["documents"] = "document", ["doc"] = "document", ["docs"] = "document",
        ["archive"] = "archive", ["archives"] = "archive", ["compressed"] = "archive",
        ["program"] = "program", ["programs"] = "program", ["app"] = "program", ["apps"] = "program", ["executable"] = "program",
    };

    /// <summary>The extension categories <c>kind:</c> understands, for menus and the host's resolver.</summary>
    public static IReadOnlyList<string> Categories { get; } = ["picture", "video", "music", "document", "archive", "program"];

    /// <summary>Explorer's size buckets, smallest first (the menu shows them in this order).</summary>
    public static IReadOnlyList<string> SizeBuckets { get; } = ["empty", "tiny", "small", "medium", "large", "huge", "gigantic"];

    /// <summary>Relative date words, most recent first (the menu shows them in this order).</summary>
    public static IReadOnlyList<string> DateWords { get; } = ["today", "yesterday", "thisweek", "lastweek", "thismonth", "lastmonth", "thisyear", "lastyear"];

    /// <param name="text">The search box text.</param>
    /// <param name="nowLocal">The current local time (relative dates are computed from it).</param>
    /// <param name="categoryExtensions">Extensions of a <see cref="Categories"/> entry; null leaves those kinds unknown.</param>
    public static ParsedSearch Parse(string? text, DateTime nowLocal, Func<string, IReadOnlyCollection<string>?>? categoryExtensions = null)
    {
        if (string.IsNullOrWhiteSpace(text))
            return ParsedSearch.Empty;

        var terms = new List<string>();
        var kind = SearchItemKind.Any;
        var extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long? minSize = null, maxSize = null;
        DateTime? after = null, before = null;
        string? content = null;

        foreach (var token in Tokenize(text))
        {
            if (token.Key is not { } key || !Keys.TryGetValue(key, out var canonical))
            {
                // "C:\path" or "note:2" are words, not filters: kept whole.
                AddTerm(terms, token.Key is null ? token.Value : token.Raw, token.Key is null && token.Quoted);
                continue;
            }

            var value = token.Value;
            var understood = canonical switch
            {
                "kind" => TryKind(value, categoryExtensions, ref kind, extensions),
                "ext" => TryExtensions(value, extensions),
                "size" => TrySize(value, ref minSize, ref maxSize),
                "modified" => TryDate(value, nowLocal, ref after, ref before),
                "content" => TryContent(value, token.Quoted, ref content),
                _ => false,
            };
            if (!understood)
                AddTerm(terms, token.Raw, quoted: false);
        }

        return new ParsedSearch
        {
            Terms = terms,
            NameText = JoinTerms(terms),
            Kind = kind,
            Extensions = extensions,
            MinSize = minSize,
            MaxSize = maxSize,
            ModifiedAfterUtc = after?.ToUniversalTime(),
            ModifiedBeforeUtc = before?.ToUniversalTime(),
            ContentText = content,
        };
    }

    /// <summary>
    /// Fills a query from a parsed search. Without an explicit <c>content:</c> filter and with
    /// <paramref name="searchContents"/> on, the words are also looked for inside files: a file matches by its name
    /// <em>or</em> its contents, as in Explorer.
    /// </summary>
    public static SearchQuery Apply(ParsedSearch search, SearchQuery query, bool searchContents)
    {
        ArgumentNullException.ThrowIfNull(search);
        ArgumentNullException.ThrowIfNull(query);
        var nameOrContent = search.ContentText is null && searchContents && search.Terms.Count > 0
            && search.Terms.All(t => t.Length >= 3 && !IsPattern(t));
        return query with
        {
            Text = search.NameText,
            Kind = search.Kind,
            Extensions = search.Extensions,
            MinSize = search.MinSize,
            MaxSize = search.MaxSize,
            ModifiedAfterUtc = search.ModifiedAfterUtc,
            ModifiedBeforeUtc = search.ModifiedBeforeUtc,
            ContentText = search.ContentText ?? (nameOrContent ? search.NameText : null),
            MatchNameOrContent = nameOrContent,
        };
    }

    /// <summary>
    /// The search text with the filter <paramref name="key"/> set to <paramref name="value"/> (any earlier value of the
    /// same filter, under any alias, is replaced); a null or empty value removes the filter. Words are kept as typed.
    /// </summary>
    public static string SetFilter(string? text, string key, string? value)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        var canonical = Keys.GetValueOrDefault(key, key);
        var kept = new List<string>();
        foreach (var token in Tokenize(text ?? string.Empty))
        {
            if (token.Key is { } existing && string.Equals(Keys.GetValueOrDefault(existing, existing), canonical, StringComparison.OrdinalIgnoreCase))
                continue;
            kept.Add(token.Raw);
        }

        if (!string.IsNullOrWhiteSpace(value))
            kept.Add(key + ":" + (value.Contains(' ', StringComparison.Ordinal) ? "\"" + value + "\"" : value));
        return string.Join(' ', kept);
    }

    /// <summary>The value of filter <paramref name="key"/> in the text (any alias), or null.</summary>
    public static string? GetFilter(string? text, string key)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        var canonical = Keys.GetValueOrDefault(key, key);
        string? found = null;
        foreach (var token in Tokenize(text ?? string.Empty))
        {
            if (token.Key is { } existing && string.Equals(Keys.GetValueOrDefault(existing, existing), canonical, StringComparison.OrdinalIgnoreCase))
                found = token.Value;
        }

        return found;
    }

    /// <summary>Removes every filter, keeping the words.</summary>
    public static string ClearFilters(string? text)
        => string.Join(' ', Tokenize(text ?? string.Empty).Where(t => t.Key is null || !Keys.ContainsKey(t.Key)).Select(t => t.Raw));

    /// <summary>A name term with wildcards matches the whole name; others match anywhere in it.</summary>
    public static bool IsPattern(string term) => term.AsSpan().IndexOfAny('*', '?') >= 0;

    /// <summary>Name terms of a plain name filter: words, and quoted phrases as one term.</summary>
    public static IReadOnlyList<string> SplitTerms(string? text)
    {
        var terms = new List<string>();
        foreach (var token in Tokenize(text ?? string.Empty))
            AddTerm(terms, token.Key is null ? token.Value : token.Raw, token.Key is null && token.Quoted);
        return terms;
    }

    // ── Tokens ───────────────────────────────────────────────

    internal readonly record struct Token(string Raw, string? Key, string Value, bool Quoted);

    /// <summary>Splits on whitespace outside quotes. <c>key:value</c> and <c>key:"quoted value"</c> become filter tokens.</summary>
    internal static List<Token> Tokenize(string text)
    {
        var tokens = new List<Token>();
        var i = 0;
        while (i < text.Length)
        {
            while (i < text.Length && char.IsWhiteSpace(text[i]))
                i++;
            if (i >= text.Length)
                break;

            var start = i;
            var value = new StringBuilder();
            string? key = null;
            var quoted = false;
            var inQuotes = false;
            while (i < text.Length && (inQuotes || !char.IsWhiteSpace(text[i])))
            {
                var c = text[i];
                if (c == '"')
                {
                    inQuotes = !inQuotes;
                    quoted = true;
                }
                else if (c == ':' && key is null && !inQuotes && !quoted && value.Length > 0 && IsKeyWord(value) && i + 1 < text.Length && !char.IsWhiteSpace(text[i + 1]))
                {
                    key = value.ToString();
                    value.Clear();
                    // An optional '=' after the colon ("kind:=folder") as Windows writes it.
                    if (i + 1 < text.Length && text[i + 1] == '=')
                        i++;
                }
                else
                {
                    value.Append(c);
                }

                i++;
            }

            var raw = text[start..i];
            if (value.Length > 0 || key is not null)
                tokens.Add(new Token(raw, key, value.ToString(), quoted));
        }

        return tokens;
    }

    private static bool IsKeyWord(StringBuilder value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (!char.IsAsciiLetter(value[i]))
                return false;
        }

        return true;
    }

    private static void AddTerm(List<string> terms, string value, bool quoted)
    {
        var trimmed = value.Trim();
        if (trimmed.Length == 0)
            return;
        if (quoted || !trimmed.Contains(' ', StringComparison.Ordinal))
        {
            terms.Add(trimmed);
            return;
        }

        foreach (var part in trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            terms.Add(part);
    }

    private static string JoinTerms(List<string> terms)
        => string.Join(' ', terms.Select(t => t.Contains(' ', StringComparison.Ordinal) ? "\"" + t + "\"" : t));

    // ── Filters ──────────────────────────────────────────────

    private static bool TryKind(string value, Func<string, IReadOnlyCollection<string>?>? categoryExtensions, ref SearchItemKind kind, HashSet<string> extensions)
    {
        if (!Kinds.TryGetValue(value.Trim(), out var category))
            return false;
        switch (category)
        {
            case "folder":
                kind = SearchItemKind.Folders;
                return true;
            case "file":
                kind = SearchItemKind.Files;
                return true;
        }

        if (categoryExtensions?.Invoke(category) is not { Count: > 0 } known)
            return false;
        kind = SearchItemKind.Files;
        extensions.UnionWith(known);
        return true;
    }

    private static bool TryExtensions(string value, HashSet<string> extensions)
    {
        var added = false;
        foreach (var part in value.Split([',', ';', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var extension = part.TrimStart('*').ToLowerInvariant();
            if (extension.Length == 0)
                continue;
            if (extension[0] != '.')
                extension = "." + extension;
            if (extension.Length < 2 || extension.AsSpan(1).IndexOfAny(['.', '*', '?', '/', '\\']) >= 0)
                return false;
            extensions.Add(extension);
            added = true;
        }

        return added;
    }

    /// <summary><c>content:"exact phrase"</c> keeps its quotes, so the phrase is looked for as a whole (see <see cref="SplitTerms"/>).</summary>
    private static bool TryContent(string value, bool quoted, ref string? content)
    {
        var text = value.Trim();
        if (text.Length == 0)
            return false;
        content = quoted ? "\"" + text + "\"" : text;
        return true;
    }

    private static bool TrySize(string value, ref long? min, ref long? max)
    {
        var text = value.Trim();
        switch (text.ToLowerInvariant())
        {
            case "empty": (min, max) = (0, 0); return true;
            case "tiny": (min, max) = (1, (16 * Kb) - 1); return true;
            case "small": (min, max) = (16 * Kb, Mb - 1); return true;
            case "medium": (min, max) = (Mb, (128 * Mb) - 1); return true;
            case "large": (min, max) = (128 * Mb, Gb - 1); return true;
            case "huge": (min, max) = (Gb, (4 * Gb) - 1); return true;
            case "gigantic": (min, max) = (4 * Gb, null); return true;
        }

        if (SplitRange(text) is { } range)
        {
            if (!TryBytes(range.From, out var from) || !TryBytes(range.To, out var to) || from > to)
                return false;
            (min, max) = (from, to);
            return true;
        }

        var (op, rest) = Operator(text);
        if (!TryBytes(rest, out var bytes))
            return false;
        switch (op)
        {
            case ">": min = bytes + 1; break;
            case ">=": min = bytes; break;
            case "<": max = Math.Max(0, bytes - 1); break;
            case "<=": max = bytes; break;
            default: (min, max) = (bytes, bytes); break;
        }

        return true;
    }

    /// <summary>"10MB", "1.5 GB", "512" (bytes), "4k". Units are binary (1 KB = 1024 bytes), as Explorer shows sizes.</summary>
    internal static bool TryBytes(string text, out long bytes)
    {
        bytes = 0;
        var span = text.Trim();
        var split = 0;
        while (split < span.Length && (char.IsAsciiDigit(span[split]) || span[split] is '.' or ','))
            split++;
        if (split == 0 || !double.TryParse(span[..split].Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number))
            return false;
        var multiplier = span[split..].Trim().ToLowerInvariant() switch
        {
            "" or "b" or "byte" or "bytes" => 1L,
            "k" or "kb" or "kib" => Kb,
            "m" or "mb" or "mib" => Mb,
            "g" or "gb" or "gib" => Gb,
            "t" or "tb" or "tib" => Tb,
            _ => 0L,
        };
        if (multiplier == 0 || double.IsInfinity(number * multiplier) || number * multiplier > long.MaxValue)
            return false;
        bytes = (long)Math.Round(number * multiplier);
        return true;
    }

    private static bool TryDate(string value, DateTime nowLocal, ref DateTime? after, ref DateTime? before)
    {
        var text = value.Trim();
        if (SplitRange(text) is { } range)
        {
            if (TryPeriod(range.From, nowLocal) is not { } from || TryPeriod(range.To, nowLocal) is not { } to || from.Start > to.End)
                return false;
            (after, before) = (from.Start, to.End);
            return true;
        }

        var (op, rest) = Operator(text);
        if (TryPeriod(rest, nowLocal) is not { } period)
            return false;
        switch (op)
        {
            case ">": after = period.End.AddTicks(1); break;
            case ">=": after = period.Start; break;
            case "<": before = period.Start.AddTicks(-1); break;
            case "<=": before = period.End; break;
            default: (after, before) = (period.Start, period.End); break;
        }

        return true;
    }

    /// <summary>A named or written period as [Start, End] in local time (End is the last tick of the period).</summary>
    internal static (DateTime Start, DateTime End)? TryPeriod(string text, DateTime nowLocal)
    {
        var today = nowLocal.Date;
        var startOfWeek = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
        var startOfMonth = new DateTime(today.Year, today.Month, 1, 0, 0, 0, nowLocal.Kind);
        var startOfYear = new DateTime(today.Year, 1, 1, 0, 0, 0, nowLocal.Kind);
        static (DateTime, DateTime) Span(DateTime start, DateTime next) => (start, next.AddTicks(-1));

        switch (text.Trim().ToLowerInvariant())
        {
            case "today": return Span(today, today.AddDays(1));
            case "yesterday": return Span(today.AddDays(-1), today);
            case "thisweek": return Span(startOfWeek, startOfWeek.AddDays(7));
            case "lastweek": return Span(startOfWeek.AddDays(-7), startOfWeek);
            case "thismonth": return Span(startOfMonth, startOfMonth.AddMonths(1));
            case "lastmonth": return Span(startOfMonth.AddMonths(-1), startOfMonth);
            case "thisyear": return Span(startOfYear, startOfYear.AddYears(1));
            case "lastyear": return Span(startOfYear.AddYears(-1), startOfYear);
        }

        var styles = DateTimeStyles.AllowWhiteSpaces;
        if (DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, styles, out var day))
            return Span(DateTime.SpecifyKind(day, nowLocal.Kind), DateTime.SpecifyKind(day.AddDays(1), nowLocal.Kind));
        if (DateTime.TryParseExact(text, "yyyy-MM", CultureInfo.InvariantCulture, styles, out var month))
            return Span(DateTime.SpecifyKind(month, nowLocal.Kind), DateTime.SpecifyKind(month.AddMonths(1), nowLocal.Kind));
        if (text.Length == 4 && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var year) && year is >= 1601 and <= 9998)
        {
            var start = new DateTime(year, 1, 1, 0, 0, 0, nowLocal.Kind);
            return Span(start, start.AddYears(1));
        }

        return null;
    }

    private static (string From, string To)? SplitRange(string text)
    {
        var at = text.IndexOf("..", StringComparison.Ordinal);
        return at <= 0 || at + 2 >= text.Length ? null : (text[..at], text[(at + 2)..]);
    }

    private static (string Op, string Value) Operator(string text)
    {
        foreach (var op in (string[])[">=", "<=", ">", "<", "="])
        {
            if (text.StartsWith(op, StringComparison.Ordinal))
                return (op == "=" ? string.Empty : op, text[op.Length..].Trim());
        }

        return (string.Empty, text);
    }
}
