using System.Globalization;
using System.Text;
using Navigator.Core.Search;
using Navigator.Plugins;

namespace Navigator.Plugin.WindowsSearch;

/// <summary>
/// Windows Search SQL for a pane search. Columns are always, in this order: path, size, modified, created, attributes
/// (<see cref="IndexQuery"/> binds them by position).
/// <list type="bullet">
/// <item>Scope: <c>SCOPE</c> (the folder and everything below) or <c>DIRECTORY</c> (the folder only).</item>
/// <item>Names: every word must match; a plain word matches anywhere in the name (<c>LIKE '%word%'</c>), <c>*</c> and
/// <c>?</c> make it a pattern for the whole name, as in Navigator's own search.</item>
/// <item>Contents: <c>CONTAINS(*, '"word*" AND "other*"')</c>, the full-text index (also matches words starting with
/// the text). With "name or contents" the two conditions are joined by OR.</item>
/// <item>Filters: extensions, size and modified time narrow the query itself, so the result limit is not used up by
/// items the host would drop. Files-or-folders is left to the host's own check.</item>
/// </list>
/// </summary>
internal static class SearchSql
{
    public const string Columns = "System.ItemPathDisplay, System.Size, System.DateModified, System.DateCreated, System.FileAttributes";

    public static string Build(PluginSearchRequest request, int limit)
    {
        ArgumentNullException.ThrowIfNull(request);
        var sql = new StringBuilder(256);
        sql.Append("SELECT TOP ").Append(Math.Max(1, limit).ToString(CultureInfo.InvariantCulture)).Append(' ').Append(Columns)
            .Append(" FROM SystemIndex WHERE ")
            .Append(request.Recursive ? "SCOPE='" : "DIRECTORY='").Append(Literal(ScopeUrl(request.Root))).Append('\'');

        var name = NameCondition(request.Text);
        var content = request.ContentText is { Length: > 0 } text ? ContentCondition(text) : null;
        if (name is not null && content is not null && request.MatchNameOrContent)
        {
            sql.Append(" AND ((").Append(name).Append(") OR ").Append(content).Append(')');
        }
        else
        {
            if (name is not null)
                sql.Append(" AND ").Append(name);
            if (content is not null)
                sql.Append(" AND ").Append(content);
        }

        if (request.Extensions.Count > 0)
        {
            sql.Append(" AND (");
            var first = true;
            foreach (var extension in request.Extensions.Order(StringComparer.OrdinalIgnoreCase))
            {
                sql.Append(first ? string.Empty : " OR ").Append("System.FileExtension = '").Append(Literal(extension)).Append('\'');
                first = false;
            }

            sql.Append(')');
        }

        if (request.MinSize is { } min)
            sql.Append(" AND System.Size >= ").Append(min.ToString(CultureInfo.InvariantCulture));
        if (request.MaxSize is { } max)
            sql.Append(" AND System.Size <= ").Append(max.ToString(CultureInfo.InvariantCulture));
        if (request.ModifiedAfterUtc is { } after)
            sql.Append(" AND System.DateModified >= '").Append(Timestamp(after)).Append('\'');
        if (request.ModifiedBeforeUtc is { } before)
            sql.Append(" AND System.DateModified <= '").Append(Timestamp(before)).Append('\'');

        return sql.ToString();
    }

    /// <summary>One LIKE per name word, joined by AND; null when the request has no words.</summary>
    internal static string? NameCondition(string text)
    {
        var terms = SearchSyntax.SplitTerms(text);
        return terms.Count == 0 ? null : string.Join(" AND ", terms.Select(t => "System.FileName LIKE '" + Literal(LikePattern(t)) + "'"));
    }

    /// <summary>One prefix phrase per content word: <c>CONTAINS(*, '"budget*" AND "2025*"')</c>; null when nothing is left.</summary>
    internal static string? ContentCondition(string text)
    {
        var terms = SearchSyntax.SplitTerms(text).Select(FullTextTerm).Where(t => t.Length > 0).ToList();
        return terms.Count == 0 ? null : "CONTAINS(*, '" + Literal(string.Join(" AND ", terms.Select(t => "\"" + t + "*\""))) + "')";
    }

    /// <summary>Windows Search compares DateModified in UTC, written as 'yyyy-MM-dd HH:mm:ss'.</summary>
    internal static string Timestamp(DateTime utc)
        => DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    /// <summary>A query that only asks whether the index holds anything below <paramref name="root"/>.</summary>
    public static string Probe(string root)
        => "SELECT TOP 1 " + Columns + " FROM SystemIndex WHERE SCOPE='" + Literal(ScopeUrl(root)) + "'";

    /// <summary>"C:\Users\me" → "file:C:/Users/me/" (the form the index stores; the slash keeps "me2" out of scope).</summary>
    internal static string ScopeUrl(string root)
    {
        var path = root.Replace('\\', '/');
        if (!path.EndsWith('/'))
            path += "/";
        return "file:" + path;
    }

    /// <summary>LIKE pattern: '*' and '?' are wildcards; LIKE's own '%', '_' and '[' are matched literally.</summary>
    internal static string LikePattern(string text)
    {
        var wildcard = text.Contains('*', StringComparison.Ordinal) || text.Contains('?', StringComparison.Ordinal);
        var pattern = new StringBuilder(text.Length + 4);
        if (!wildcard)
            pattern.Append('%');
        foreach (var c in text)
        {
            switch (c)
            {
                case '*' when wildcard:
                    pattern.Append('%');
                    break;
                case '?' when wildcard:
                    pattern.Append('_');
                    break;
                case '%' or '_' or '[':
                    pattern.Append('[').Append(c).Append(']');
                    break;
                default:
                    pattern.Append(c);
                    break;
            }
        }

        if (!wildcard)
            pattern.Append('%');
        return pattern.ToString();
    }

    /// <summary>A phrase for CONTAINS: double quotes cannot be escaped there, so they are dropped.</summary>
    internal static string FullTextTerm(string text) => text.Replace("\"", string.Empty, StringComparison.Ordinal).Trim();

    /// <summary>A SQL string literal's content: single quotes doubled.</summary>
    internal static string Literal(string text) => text.Replace("'", "''", StringComparison.Ordinal);
}
