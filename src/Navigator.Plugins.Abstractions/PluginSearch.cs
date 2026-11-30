using Navigator.Core.IO;
using Navigator.Core.Search;

namespace Navigator.Plugins;

/// <summary>A search the user started in a pane (the search box or the omnibar).</summary>
/// <param name="Root">Local folder searched.</param>
/// <param name="Text">What to look for in names: a substring, or a pattern with <c>*</c> and <c>?</c>.</param>
/// <param name="ContentText">Text to look for inside files; null for a name search.</param>
/// <param name="Recursive">Include subfolders.</param>
/// <param name="IncludeHidden">Include hidden and system items.</param>
/// <param name="MaxResults">Stop after this many results.</param>
/// <remarks>
/// <paramref name="Text"/> holds words that must all appear in the name; a quoted phrase is one word
/// (<see cref="SearchSyntax.SplitTerms"/> splits it). The filters below (API 1.4) narrow the results; the host checks
/// them again on whatever a provider returns, so a provider may ignore the ones it cannot express.
/// </remarks>
public sealed record PluginSearchRequest(string Root, string Text, string? ContentText, bool Recursive, bool IncludeHidden, int MaxResults)
{
    /// <summary>Files only, folders only, or both.</summary>
    public SearchItemKind Kind { get; init; } = SearchItemKind.Any;

    /// <summary>Allowed extensions with the dot (".jpg"); empty = any.</summary>
    public IReadOnlySet<string> Extensions { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Smallest file size in bytes (a size filter returns files only).</summary>
    public long? MinSize { get; init; }

    /// <summary>Largest file size in bytes.</summary>
    public long? MaxSize { get; init; }

    /// <summary>Inclusive lower bound of the last-modified time (UTC).</summary>
    public DateTime? ModifiedAfterUtc { get; init; }

    /// <summary>Inclusive upper bound of the last-modified time (UTC).</summary>
    public DateTime? ModifiedBeforeUtc { get; init; }

    /// <summary>With <see cref="ContentText"/>: an item matching by name is a result too ("name or contents").</summary>
    public bool MatchNameOrContent { get; init; }

    /// <summary>The request for a host query, filters included.</summary>
    public static PluginSearchRequest From(SearchQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        return new PluginSearchRequest(query.Root, query.Text, query.ContentText, query.Recursive, query.IncludeHidden, query.MaxResults)
        {
            Kind = query.Kind,
            Extensions = query.Extensions,
            MinSize = query.MinSize,
            MaxSize = query.MaxSize,
            ModifiedAfterUtc = query.ModifiedAfterUtc,
            ModifiedBeforeUtc = query.ModifiedBeforeUtc,
            MatchNameOrContent = query.MatchNameOrContent,
        };
    }
}

/// <summary>
/// Answers pane searches from an index instead of walking folders (plugin API 1.3), such as the Windows Search index.
/// The first provider that accepts a request serves it; otherwise Navigator's own search runs. A provider that fails
/// before it produced any result is replaced by Navigator's own search for that request.
/// </summary>
public interface ISearchProvider
{
    /// <summary>Stable id, unique across plugins.</summary>
    string Id { get; }

    /// <summary>
    /// Whether this provider can answer <paramref name="request"/> completely (e.g. the folder is indexed). Called off the
    /// UI thread before every search; answer from a cache when possible. Waited for at most a second.
    /// </summary>
    ValueTask<bool> CanSearchAsync(PluginSearchRequest request, CancellationToken cancellationToken);

    /// <summary>Results in batches; local entries (<see cref="FileEntry.IsRemote"/> false). Runs off the UI thread.</summary>
    IAsyncEnumerable<IReadOnlyList<FileEntry>> SearchAsync(PluginSearchRequest request, CancellationToken cancellationToken);
}
