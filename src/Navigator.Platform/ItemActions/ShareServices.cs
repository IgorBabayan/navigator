using System.Runtime.Versioning;
using Navigator.Core.Platform;

namespace Navigator.Platform.ItemActions;

/// <summary>Linux has no system share sheet: files go to the user's mail composer as attachments (xdg-email).</summary>
[SupportedOSPlatform("linux")]
public sealed class LinuxShareService : IShareService
{
    /// <summary>Id of the mail target (the presentation layer shows it under a localized name).</summary>
    public const string MailTarget = "mail";

    private readonly Lazy<string?> _mail = new(() => ProcessRunner.FindOnPath("xdg-email"));

    public bool IsSupported => _mail.Value is not null;

    public Task<IReadOnlyList<ShareTarget>> GetTargetsAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<ShareTarget>>(_mail.Value is null ? [] : [new ShareTarget(MailTarget, "Email", "Email")]);

    public Task<bool> ShareAsync(IReadOnlyList<string> paths, ShareTarget target, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(target);
        if (_mail.Value is not { } mail || target.Id != MailTarget)
            return Task.FromResult(false);
        var arguments = new List<string>(paths.Count * 2);
        foreach (var path in paths)
        {
            if (File.Exists(path))
            {
                arguments.Add("--attach");
                arguments.Add(Path.GetFullPath(path));
            }
        }

        return Task.FromResult(arguments.Count > 0 && ProcessRunner.Start(mail, arguments));
    }
}
