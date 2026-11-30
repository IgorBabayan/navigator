using System.IO.Compression;
using Navigator.Core.Archives;
using Navigator.Core.Navigation;
using Navigator.Plugins;

namespace Navigator.Presentation.Services;

/// <summary>
/// ZIP archives browsed as read-only folders (<c>zip://</c> addresses, see <see cref="ArchiveAddress"/>). Listing uses
/// the archive's cached folder index; opening or downloading a file decompresses just that entry. Every change is
/// refused: files leave an archive through Download (or the Extract commands on the archive itself).
/// </summary>
public sealed class ArchiveFileSystem : IRemoteFileSystem
{
    public static ArchiveFileSystem Instance { get; } = new();

    public IReadOnlyList<string> Schemes { get; } = [ArchiveAddress.Scheme];

    public Task<IReadOnlyList<RemoteEntry>> ListAsync(RemoteAddress folder, CancellationToken cancellationToken)
        => Task.Run<IReadOnlyList<RemoteEntry>>(() =>
        {
            var (index, inner, _) = Open(folder);
            var items = index.List(inner) ?? throw new RemoteFileSystemException(RemoteErrorKind.NotFound, inner);
            return [.. items.Select(i => new RemoteEntry(i.Name, i.IsDirectory, i.Length, i.LastWriteTimeUtc))];
        }, cancellationToken);

    public Task<RemoteEntry?> GetEntryAsync(RemoteAddress address, CancellationToken cancellationToken)
        => Task.Run(() =>
        {
            var (index, inner, _) = Open(address);
            return index.Get(inner) is { } item ? new RemoteEntry(item.Name, item.IsDirectory, item.Length, item.LastWriteTimeUtc) : null;
        }, cancellationToken);

    public Task<Stream> OpenReadAsync(RemoteAddress file, CancellationToken cancellationToken)
        => Task.Run<Stream>(() =>
        {
            var (index, inner, archivePath) = Open(file);
            if (index.Get(inner) is not { IsDirectory: false, EntryName: { } entryName })
                throw new RemoteFileSystemException(RemoteErrorKind.NotFound, inner);
            var archive = ZipFile.OpenRead(archivePath);
            try
            {
                var entry = archive.GetEntry(entryName) ?? throw new RemoteFileSystemException(RemoteErrorKind.NotFound, inner);
                return new OwnedStream(entry.Open(), archive, entry.Length);
            }
            catch
            {
                archive.Dispose();
                throw;
            }
        }, cancellationToken);

    public Task UploadAsync(Stream source, RemoteAddress target, CancellationToken cancellationToken) => ReadOnly();

    public Task CreateFolderAsync(RemoteAddress folder, CancellationToken cancellationToken) => ReadOnly();

    public Task DeleteAsync(RemoteAddress address, bool isDirectory, CancellationToken cancellationToken) => ReadOnly();

    public Task RenameAsync(RemoteAddress address, string newName, CancellationToken cancellationToken) => ReadOnly();

    /// <summary>The archive's file name for its root ("photos.zip"); null below the root.</summary>
    public static string? DisplayName(RemoteAddress address)
        => address.IsRoot && ArchiveAddress.TryParse(address, out var archivePath, out _) ? Path.GetFileName(archivePath) : null;

    /// <summary>"Up" from an archive's root: the folder holding the archive.</summary>
    public static string? LocalParent(RemoteAddress address)
        => address.IsRoot && ArchiveAddress.TryParse(address, out var archivePath, out _) ? Path.GetDirectoryName(archivePath) : null;

    private static (ZipFolderIndex Index, string Inner, string ArchivePath) Open(RemoteAddress address)
    {
        if (!ArchiveAddress.TryParse(address, out var archivePath, out var inner))
            throw new RemoteFileSystemException(RemoteErrorKind.NotFound, address.ToString());
        try
        {
            return (ZipFolderIndex.Load(archivePath), inner, archivePath);
        }
        catch (FileNotFoundException ex)
        {
            throw new RemoteFileSystemException(RemoteErrorKind.NotFound, ex.Message, ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new RemoteFileSystemException(RemoteErrorKind.AccessDenied, ex.Message, ex);
        }
        catch (InvalidDataException ex)
        {
            throw new RemoteFileSystemException(RemoteErrorKind.Other, ex.Message, ex);
        }
    }

    private static Task ReadOnly() => Task.FromException(new RemoteFileSystemException(RemoteErrorKind.AccessDenied, "The archive is read-only."));

    /// <summary>An entry's stream that also closes its archive; its length is the entry's (decompressing streams have none).</summary>
    private sealed class OwnedStream(Stream inner, IDisposable owner, long length) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => length;

        public override long Position
        {
            get => inner.Position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

        public override int Read(Span<byte> buffer) => inner.Read(buffer);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => inner.ReadAsync(buffer, offset, count, cancellationToken);

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                owner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
