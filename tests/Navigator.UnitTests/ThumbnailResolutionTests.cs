using Navigator.Core.IO;
using Navigator.Presentation.Items;
using Navigator.Presentation.Localization;
using Navigator.Presentation.Services;

namespace Navigator.UnitTests;

/// <summary>
/// A thumbnail decoded for a small layout (Details) must be replaced by a sharper one when the folder switches to a
/// larger layout (Large icons) without a refresh, and a larger one must not be decoded again for smaller layouts.
/// </summary>
[TestClass]
public sealed class ThumbnailResolutionTests
{
    private static FileItemViewModel Picture()
    {
        var path = Path.Combine(Path.GetTempPath(), "navigator-thumbs", "shot.png");
        var entry = new FileEntry("shot.png", path, false, 1024, DateTime.UtcNow, DateTime.UtcNow, FileAttributes.Normal);
        return new FileItemViewModel(entry, new ItemDisplayContext(new Localizer(), showExtensions: true));
    }

    [TestMethod]
    public void LargerLayout_ReplacesTheSmallerThumbnail()
    {
        var provider = new FakeProvider();
        var item = Picture();

        item.RequestThumbnail(provider, 40);
        var small = item.Thumbnail;
        item.RequestThumbnail(provider, 224);

        CollectionAssert.AreEqual(new[] { 40, 224 }, provider.Requested);
        Assert.IsNotNull(small);
        Assert.AreNotSame(small, item.Thumbnail);
        Assert.AreEqual(224, item.ThumbnailPixelSize);
    }

    [TestMethod]
    public void SmallerOrSameLayout_KeepsTheThumbnailWithoutDecodingAgain()
    {
        var provider = new FakeProvider();
        var item = Picture();

        item.RequestThumbnail(provider, 224);
        var large = item.Thumbnail;
        item.RequestThumbnail(provider, 40);
        item.RequestThumbnail(provider, 224);

        CollectionAssert.AreEqual(new[] { 224 }, provider.Requested);
        Assert.AreSame(large, item.Thumbnail);
    }

    [TestMethod]
    public void LargerRequest_SupersedesASmallerDecodeStillUnderWay()
    {
        var provider = new FakeProvider { Pending = true };
        var item = Picture();

        item.RequestThumbnail(provider, 40);
        item.RequestThumbnail(provider, 224);
        item.RequestThumbnail(provider, 224); // the bigger decode is under way: not queued twice

        CollectionAssert.AreEqual(new[] { 40, 224 }, provider.Requested);
        Assert.IsTrue(provider.Tokens[0].IsCancellationRequested, "the small decode is cancelled");
        Assert.IsFalse(provider.Tokens[1].IsCancellationRequested);

        provider.Complete(1);
        Assert.AreEqual(224, item.ThumbnailPixelSize);
        Assert.IsTrue(item.HasThumbnail);
    }

    [TestMethod]
    public void FailedLargerDecode_KeepsTheSmallerThumbnail()
    {
        var provider = new FakeProvider();
        var item = Picture();

        item.RequestThumbnail(provider, 40);
        var small = item.Thumbnail;
        provider.ReturnNull = true;
        item.RequestThumbnail(provider, 224);

        Assert.AreSame(small, item.Thumbnail);
        Assert.AreEqual(40, item.ThumbnailPixelSize);
    }

    [TestMethod]
    public void CancelledDecode_LeavesNoThumbnailAndCanBeRequestedAgain()
    {
        var provider = new FakeProvider { Pending = true };
        var item = Picture();

        item.RequestThumbnail(provider, 224);
        item.CancelThumbnail();
        Assert.IsFalse(item.HasThumbnail);

        provider.Pending = false;
        item.RequestThumbnail(provider, 224);

        Assert.AreEqual(2, provider.Requested.Count);
        Assert.IsTrue(item.HasThumbnail);
    }

    private sealed class FakeProvider : IThumbnailProvider
    {
        private readonly List<TaskCompletionSource<object?>> _pending = [];

        public List<int> Requested { get; } = [];

        public List<CancellationToken> Tokens { get; } = [];

        public bool Pending { get; set; }

        public bool ReturnNull { get; set; }

        public bool CanCreateThumbnail(FileEntry entry) => true;

        public Task<object?> GetThumbnailAsync(FileEntry entry, int pixelSize, CancellationToken cancellationToken)
        {
            Requested.Add(pixelSize);
            Tokens.Add(cancellationToken);
            var result = ReturnNull ? null : new object();
            if (!Pending)
            {
                _pending.Add(new TaskCompletionSource<object?>());
                return Task.FromResult(result);
            }

            // Continuations run inline on completion, so the test observes the item right after Complete.
            var source = new TaskCompletionSource<object?>();
            _pending.Add(source);
            cancellationToken.Register(() => source.TrySetCanceled(cancellationToken));
            return source.Task;
        }

        public void Complete(int index) => _pending[index].TrySetResult(new object());

        public bool CanCreatePreviewImage(FileEntry entry) => false;

        public Task<object?> GetPreviewImageAsync(FileEntry entry, int pixelSize, CancellationToken cancellationToken) => Task.FromResult<object?>(null);

        public Task ClearDiskCacheAsync() => Task.CompletedTask;
    }
}
