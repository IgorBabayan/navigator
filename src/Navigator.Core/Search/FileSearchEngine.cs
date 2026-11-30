using System.Buffers;
using System.IO.Enumeration;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using Navigator.Core.IO;

namespace Navigator.Core.Search;

public enum SearchItemKind
{
    Any,
    Files,
    Folders,
}

/// <summary>Search criteria. Empty <see cref="Text"/> matches every name (useful with filters only).</summary>
public sealed record SearchQuery
{
    public required string Root { get; init; }

    /// <summary>
    /// Words that must all appear in the name ("annual report" finds "report_annual.pdf"); a quoted phrase is one word,
    /// and a word with '*' or '?' is a pattern for the whole name (see <see cref="SearchSyntax.SplitTerms"/>).
    /// </summary>
    public string Text { get; init; } = string.Empty;

    public bool Recursive { get; init; } = true;

    public SearchItemKind Kind { get; init; } = SearchItemKind.Any;

    /// <summary>Lower-case extensions including the dot (".jpg"). Empty = any.</summary>
    public IReadOnlySet<string> Extensions { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public long? MinSize { get; init; }

    public long? MaxSize { get; init; }

    public DateTime? ModifiedAfterUtc { get; init; }

    public DateTime? ModifiedBeforeUtc { get; init; }

    public bool IncludeHidden { get; init; }

    /// <summary>
    /// Optional words that must appear inside the file (UTF-8/ASCII text files only); split like <see cref="Text"/>, so
    /// every word must occur somewhere in the file and a quoted phrase must occur as written.
    /// </summary>
    public string? ContentText { get; init; }

    /// <summary>
    /// With <see cref="ContentText"/>: an item also matches by its name alone (Explorer's "name or contents"). Folders and
    /// binary files are then found by name, and a file whose name matches is never read. False: the contents must match.
    /// </summary>
    public bool MatchNameOrContent { get; init; }

    public long MaxContentFileSize { get; init; } = 32L * 1024 * 1024;

    public int MaxResults { get; init; } = 5000;

    public int MaxDepth { get; init; } = 64;

    /// <summary>Extra filter (e.g. "has tag X") evaluated after the cheap checks.</summary>
    public Func<FileEntry, bool>? Predicate { get; init; }
}

/// <summary>
/// Cross-platform fallback search: breadth-first walk with cheap name filtering inside the enumerator
/// (non-matching entries are never materialized), symlinked folders are not followed, results stream
/// out in batches, and cancellation stops the walk immediately. No index is built.
/// </summary>
public static class FileSearchEngine
{
    private const int BatchSize = 64;
    private static readonly TimeSpan FlushInterval = TimeSpan.FromMilliseconds(120);

    public static async IAsyncEnumerable<IReadOnlyList<FileEntry>> SearchAsync(SearchQuery query, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var channel = Channel.CreateBounded<FileEntry[]>(new BoundedChannelOptions(8) { SingleReader = true, SingleWriter = true });
        var producer = Task.Run(() => Produce(query, channel.Writer, cancellationToken), cancellationToken);

        await foreach (var batch in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            yield return batch;

        await producer.ConfigureAwait(false);
    }

    private static async Task Produce(SearchQuery query, ChannelWriter<FileEntry[]> writer, CancellationToken token)
    {
        Exception? failure = null;
        try
        {
            var matcher = new NameMatcher(query.Text);
            var contentTerms = string.IsNullOrEmpty(query.ContentText) ? null : SearchSyntax.SplitTerms(query.ContentText);
            if (contentTerms is { Count: 0 })
                contentTerms = null;
            var pending = new Queue<(string Path, int Depth)>();
            pending.Enqueue((PathUtil.TrimTrailingSeparator(query.Root), 0));
            var buffer = new List<FileEntry>(BatchSize);
            var found = 0;
            var lastFlush = Environment.TickCount64;

            var options = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = false,
                AttributesToSkip = query.IncludeHidden ? 0 : FileAttributes.Hidden | FileAttributes.System,
                ReturnSpecialDirectories = false,
            };

            while (pending.TryDequeue(out var current))
            {
                token.ThrowIfCancellationRequested();
                List<string>? subdirectories = query.Recursive && current.Depth < query.MaxDepth ? [] : null;

                FileSystemEnumerable<FileEntry?> enumerable;
                try
                {
                    enumerable = new FileSystemEnumerable<FileEntry?>(
                        current.Path,
                        (ref FileSystemEntry entry) =>
                        {
                            if (subdirectories is not null && entry.IsDirectory && (entry.Attributes & FileAttributes.ReparsePoint) == 0)
                                subdirectories.Add(entry.ToFullPath());

                            return MatchesCheap(ref entry, query, matcher, contentTerms is not null) ? FileEntry.FromEnumeration(ref entry) : null;
                        },
                        options);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                try
                {
                    foreach (var entry in enumerable)
                    {
                        token.ThrowIfCancellationRequested();
                        if (entry is null)
                            continue;
                        if (query.Predicate is not null && !query.Predicate(entry))
                            continue;
                        // Name or contents: a matching name is enough, so the file is never opened.
                        if (contentTerms is not null && !(query.MatchNameOrContent && matcher.Matches(entry.Name))
                            && !ContainsAll(entry, contentTerms, query.MaxContentFileSize, token))
                            continue;

                        buffer.Add(entry);
                        found++;
                        if (buffer.Count >= BatchSize || Environment.TickCount64 - lastFlush > FlushInterval.TotalMilliseconds)
                        {
                            await writer.WriteAsync([.. buffer], token).ConfigureAwait(false);
                            buffer.Clear();
                            lastFlush = Environment.TickCount64;
                        }

                        if (found >= query.MaxResults)
                            break;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Folder vanished or became unreadable mid-walk: skip it and keep searching.
                }

                if (found >= query.MaxResults)
                    break;

                if (subdirectories is not null)
                {
                    foreach (var directory in subdirectories)
                        pending.Enqueue((directory, current.Depth + 1));
                }
            }

            if (buffer.Count > 0)
                await writer.WriteAsync([.. buffer], token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            failure = ex;
        }
        finally
        {
            writer.TryComplete(failure);
        }
    }

    private static bool MatchesCheap(ref FileSystemEntry entry, SearchQuery query, NameMatcher matcher, bool contentSearch)
    {
        var isDirectory = entry.IsDirectory;
        if ((query.Kind == SearchItemKind.Files && isDirectory) || (query.Kind == SearchItemKind.Folders && !isDirectory))
            return false;

        if (!query.IncludeHidden && entry.FileName.Length > 1 && entry.FileName[0] == '.')
            return false;

        var nameMatches = matcher.Matches(entry.FileName);
        if (!nameMatches && !(contentSearch && query.MatchNameOrContent && !isDirectory))
            return false;

        if (!MatchesExtension(entry.FileName, isDirectory, query.Extensions)
            || !MatchesSizeAndDate(isDirectory, entry.Length, entry.LastWriteTimeUtc.UtcDateTime, query))
            return false;

        // A content search returns files; with "name or contents" a folder or file whose name matches is a result too.
        return !contentSearch || !isDirectory || (query.MatchNameOrContent && nameMatches);
    }

    /// <summary>
    /// The query's filters (kind, hidden items, extensions, size, modified time) applied to an entry that came from
    /// elsewhere, such as a search index: the name and contents were already matched there.
    /// </summary>
    public static bool MatchesFilters(FileEntry entry, SearchQuery query)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(query);
        var isDirectory = entry.IsDirectory;
        if ((query.Kind == SearchItemKind.Files && isDirectory) || (query.Kind == SearchItemKind.Folders && !isDirectory))
            return false;
        if (!query.IncludeHidden && (entry.IsHidden || (entry.Name.Length > 1 && entry.Name[0] == '.')))
            return false;
        return MatchesExtension(entry.Name, isDirectory, query.Extensions)
            && MatchesSizeAndDate(isDirectory, entry.Length, entry.LastWriteTimeUtc, query);
    }

    private static bool MatchesExtension(ReadOnlySpan<char> name, bool isDirectory, IReadOnlySet<string> extensions)
    {
        if (extensions.Count == 0)
            return true;
        if (isDirectory)
            return false;
        var dot = name.LastIndexOf('.');
        return dot > 0 && extensions.Contains(name[dot..].ToString());
    }

    private static bool MatchesSizeAndDate(bool isDirectory, long length, DateTime modifiedUtc, SearchQuery query)
    {
        if (!isDirectory)
        {
            if (query.MinSize is { } min && length < min)
                return false;
            if (query.MaxSize is { } max && length > max)
                return false;
        }
        else if (query.MinSize is not null || query.MaxSize is not null)
        {
            return false; // a size filter asks for files (folders have no size of their own)
        }

        if (query.ModifiedAfterUtc is { } after && modifiedUtc < after)
            return false;
        return query.ModifiedBeforeUtc is not { } before || modifiedUtc <= before;
    }

    /// <summary>Streaming, case-insensitive scan for one text. Files that look binary (NUL in the first block) are skipped.</summary>
    internal static bool ContainsText(FileEntry entry, string text, long maxSize, CancellationToken token)
        => ContainsAll(entry, [text], maxSize, token);

    /// <summary>
    /// Streaming, case-insensitive scan: true once every term was seen somewhere in the file (one pass, whatever the
    /// number of terms). Files that look binary (NUL in the first block) or are larger than <paramref name="maxSize"/> are skipped.
    /// </summary>
    internal static bool ContainsAll(FileEntry entry, IReadOnlyList<string> terms, long maxSize, CancellationToken token)
    {
        var longest = 0;
        foreach (var term in terms)
            longest = Math.Max(longest, term.Length);
        if (entry.IsDirectory || entry.Length > maxSize || entry.Length < longest || longest == 0)
            return false;

        var pending = new List<string>(terms);
        var charBuffer = ArrayPool<char>.Shared.Rent(64 * 1024 + longest);
        try
        {
            using var stream = new FileStream(entry.FullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 64 * 1024);
            var carried = 0;
            var first = true;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var read = reader.Read(charBuffer, carried, 64 * 1024);
                if (read == 0)
                    return false;

                var window = charBuffer.AsSpan(0, carried + read);
                if (first && window[carried..].Contains('\0'))
                    return false;
                first = false;

                for (var i = pending.Count - 1; i >= 0; i--)
                {
                    if (window.Contains(pending[i], StringComparison.OrdinalIgnoreCase))
                        pending.RemoveAt(i);
                }

                if (pending.Count == 0)
                    return true;

                // Keep the tail so that a match spanning two reads is still found.
                carried = Math.Min(longest - 1, window.Length);
                window[^carried..].CopyTo(charBuffer);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            ArrayPool<char>.Shared.Return(charBuffer);
        }
    }

    /// <summary>Every term must match: a pattern the whole name, a word anywhere in it (case-insensitive).</summary>
    private sealed class NameMatcher
    {
        private readonly string[] _terms;
        private readonly bool[] _isPattern;

        public NameMatcher(string text)
        {
            _terms = [.. SearchSyntax.SplitTerms(text)];
            _isPattern = [.. _terms.Select(SearchSyntax.IsPattern)];
        }

        public bool Matches(ReadOnlySpan<char> name)
        {
            for (var i = 0; i < _terms.Length; i++)
            {
                var matches = _isPattern[i]
                    ? FileSystemName.MatchesSimpleExpression(_terms[i], name, ignoreCase: true)
                    : name.Contains(_terms[i], StringComparison.OrdinalIgnoreCase);
                if (!matches)
                    return false;
            }

            return true;
        }
    }
}
