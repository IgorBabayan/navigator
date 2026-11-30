using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Navigator.Core.IO;
using Navigator.Plugins;

namespace Navigator.Plugin.Ratings;

/// <summary>Star ratings on Windows: a Rating column and a Rating menu. Initialization only registers them.</summary>
public sealed class RatingsPlugin : INavigatorPlugin
{
    public void Initialize(IPluginContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!OperatingSystem.IsWindows())
            return;
        var text = new PluginStrings(typeof(RatingsPlugin).Assembly, () => context.Language);
        var store = new RatingStore();
        var decorator = new RatingColumn(store, text);
        context.AddFolderDecorator(decorator);
        context.AddMenuProvider(new RatingMenu(store, decorator, text, context.Ui));
    }
}

/// <summary>
/// Reads and writes System.Rating through the file's property handler (the same one Explorer uses). Ratings read once
/// are remembered by path, size and modification time, so reopening a folder costs nothing.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe partial class RatingStore
{
    private const int MaxRemembered = 20_000;
    private const uint ReadWrite = 0x2;     // GPS_READWRITE
    private const uint BestEffort = 0x40;   // GPS_BESTEFFORT: what the handler can give quickly
    private const ushort UnsignedInt = 19;  // VT_UI4

    private static readonly Guid PropertyStoreInterface = new("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");
    private static readonly PropertyKey Rating = new(new Guid("64440492-4C8B-11D1-8B70-080036B11A03"), 9);

    private readonly ConcurrentDictionary<(string Path, long Length, DateTime Modified), int> _known = new();

    /// <summary>Stars (0–5) of a file; 0 when unrated or unreadable.</summary>
    public int Read(FileEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var key = (entry.FullPath, entry.Length, entry.LastWriteTimeUtc);
        if (_known.TryGetValue(key, out var stars))
            return stars;
        stars = Read(entry.FullPath);
        if (_known.Count >= MaxRemembered)
            _known.Clear();
        _known[key] = stars;
        return stars;
    }

    public int Read(string path)
    {
        EnsureApartment();
        var store = Open(path, BestEffort);
        if (store == 0)
            return 0;
        try
        {
            var value = default(PropVariant);
            var key = Rating;
            if (((delegate* unmanaged[Stdcall]<nint, PropertyKey*, PropVariant*, int>)(*(nint**)store)[5])(store, &key, &value) < 0)
                return 0;
            try
            {
                return value.Type == UnsignedInt ? RatingScale.ToStars(value.UInt32) : 0;
            }
            finally
            {
                _ = PropVariantClear(&value);
            }
        }
        finally
        {
            Release(store);
        }
    }

    /// <summary>Writes the stars into the file (0 removes the rating). False when the file's type or state refuses it.</summary>
    public bool Write(string path, int stars)
    {
        EnsureApartment();
        var store = Open(path, ReadWrite);
        if (store == 0)
            return false;
        try
        {
            var key = Rating;
            var value = new PropVariant { Type = stars > 0 ? UnsignedInt : (ushort)0, UInt32 = RatingScale.FromStars(stars) };
            var table = *(nint**)store;
            if (((delegate* unmanaged[Stdcall]<nint, PropertyKey*, PropVariant*, int>)table[6])(store, &key, &value) < 0)
                return false;
            if (((delegate* unmanaged[Stdcall]<nint, int>)table[7])(store) < 0)
                return false;
            foreach (var known in _known.Keys.Where(k => string.Equals(k.Path, path, StringComparison.OrdinalIgnoreCase)).ToList())
                _known.TryRemove(known, out _);
            return true;
        }
        finally
        {
            Release(store);
        }
    }

    private static nint Open(string path, uint flags)
    {
        nint store = 0;
        var id = PropertyStoreInterface;
        return SHGetPropertyStoreFromParsingName(path, 0, flags, &id, &store) >= 0 ? store : 0;
    }

    private static void EnsureApartment() => _ = CoInitializeEx(0, 0);

    private static void Release(nint unknown)
    {
        if (unknown != 0)
            _ = ((delegate* unmanaged[Stdcall]<nint, uint>)(*(nint**)unknown)[2])(unknown);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey(Guid formatId, uint propertyId)
    {
        public Guid FormatId = formatId;
        public uint PropertyId = propertyId;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)]
        public ushort Type;

        [FieldOffset(8)]
        public uint UInt32;
    }

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SHGetPropertyStoreFromParsingName(string path, nint bindContext, uint flags, Guid* interfaceId, nint* store);

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint reserved, uint coInit);

    [LibraryImport("ole32.dll")]
    private static partial int PropVariantClear(PropVariant* value);
}

/// <summary>
/// The "Rating" column of the details view. Hidden until chosen in the column header menu: while it is hidden no file is
/// read. Shown, it reads the ratings of rateable files in batches off the UI thread, newest results first on screen.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class RatingColumn(RatingStore store, PluginStrings text) : IFolderDecorator
{
    public const string ColumnId = "rating";
    private const int BatchSize = 64;

    public string Id => "ratings";

    public IReadOnlyList<PluginColumn> Columns => [new PluginColumn(ColumnId, text["Ratings.Column"], 110, IsVisibleByDefault: false)];

    public event EventHandler<FolderDecorationsChangedEventArgs>? Changed;

    public bool AppliesTo(string folderPath) => true;

    public async IAsyncEnumerable<FolderDecoration> DecorateAsync(FolderDecorationRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.VisibleColumns.Contains(ColumnId))
            yield break;
        var rateable = request.Entries.Where(e => !e.IsDirectory && RatingScale.CanRate(e.Name)).ToList();
        for (var start = 0; start < rateable.Count; start += BatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batch = rateable.GetRange(start, Math.Min(BatchSize, rateable.Count - start));
            var items = await Task.Run(() =>
            {
                var found = new Dictionary<string, ItemDecoration>(StringComparer.Ordinal);
                foreach (var entry in batch)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (store.Read(entry) is var stars and > 0)
                        found[entry.Name] = new ItemDecoration { Cells = new Dictionary<string, string>(1) { [ColumnId] = RatingScale.Text(stars) } };
                }

                return found;
            }, cancellationToken).ConfigureAwait(false);
            if (items.Count > 0)
                yield return new FolderDecoration { Items = items };
        }
    }

    public Task ExecuteAsync(string commandId, string folderPath, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Ratings in <paramref name="folder"/> changed: panes showing it read them again.</summary>
    public void Invalidate(string? folder) => Changed?.Invoke(this, folder is null ? FolderDecorationsChangedEventArgs.Everywhere : new FolderDecorationsChangedEventArgs(folder));
}

/// <summary>"Rating" in the item menu: No rating, 1–5 stars, the current one checked (for a single file).</summary>
[SupportedOSPlatform("windows")]
internal sealed class RatingMenu(RatingStore store, RatingColumn column, PluginStrings text, IPluginUi ui) : IItemMenuProvider
{
    /// <summary>Larger selections are left to batch tools: each file is rewritten.</summary>
    private const int MaxFiles = 500;

    public string Id => "ratings";

    public async Task<IReadOnlyList<PluginMenuItem>> GetItemsAsync(PluginMenuRequest request, CancellationToken menuLifetime)
    {
        ArgumentNullException.ThrowIfNull(request);
        var paths = request.IsBackground ? [] : request.Paths;
        if (paths.Count is 0 or > MaxFiles || !paths.All(RatingScale.CanRate))
            return [];
        var current = paths.Count == 1 ? await Task.Run(() => store.Read(paths[0]), menuLifetime).ConfigureAwait(false) : -1;

        var choices = new List<PluginMenuItem>(RatingScale.MaxStars + 1);
        for (var stars = 0; stars <= RatingScale.MaxStars; stars++)
        {
            var chosen = stars;
            choices.Add(new PluginMenuItem(Label(stars))
            {
                IconKey = stars == 0 ? "StarOffOutline" : "Star",
                IsChecked = chosen == current,
                Invoke = _ => SetAsync(paths, chosen),
            });
        }

        return [new PluginMenuItem(text["Ratings.Menu"]) { IconKey = "StarOutline", Children = choices }];
    }

    internal string Label(int stars) => stars switch
    {
        0 => text["Ratings.None"],
        1 => RatingScale.Text(1) + "  " + text["Ratings.Stars1"],
        _ => RatingScale.Text(stars) + "  " + text.Format("Ratings.StarsMany", stars),
    };

    private async Task SetAsync(IReadOnlyList<string> paths, int stars)
    {
        var failed = await Task.Run(() => paths.Where(p => !store.Write(p, stars)).Select(Path.GetFileName).ToList()).ConfigureAwait(true);
        foreach (var folder in paths.Select(Path.GetDirectoryName).Distinct(StringComparer.OrdinalIgnoreCase))
            column.Invalidate(folder);
        if (failed.Count > 0)
            ui.Notify(text["Ratings.Menu"], text.Format("Ratings.Failed", string.Join(", ", failed.Take(5))), PluginNotificationKind.Error);
    }
}
