using CursorPocket.Core.Models;

namespace CursorPocket.Core.Services;

public sealed record DirectCaptureShortcut(char Digit, CaptureActionId Action)
{
    public string Text => $"{DirectCaptureShortcuts.Prefix}{Digit}";
}

/// <param name="Detail">One short line; the launch notice trims anything longer.</param>
/// <param name="Explanation">The full sentence for Settings, where text can wrap.</param>
public sealed record DirectShortcutNotice(string Title, string Detail, string Explanation);

/// <summary>
/// The always-registered Ctrl+Alt+digit combinations that start a capture without
/// opening command mode. The digit row is the whole set, in keyboard order.
/// </summary>
public static class DirectCaptureShortcuts
{
    public const string Prefix = "Ctrl+Alt+";

    public static IReadOnlyList<DirectCaptureShortcut> All { get; } =
    [
        new('1', CaptureActionId.Region),
        new('2', CaptureActionId.Window),
        new('3', CaptureActionId.Display),
        new('4', CaptureActionId.AllDisplays),
        new('5', CaptureActionId.PreviousRegion),
        new('6', CaptureActionId.Video),
        new('7', CaptureActionId.RepeatVideo),
        new('8', CaptureActionId.Audio),
        new('9', CaptureActionId.Text),
        new('0', CaptureActionId.Link),
    ];

    public static CaptureActionId? ActionFor(char digit) =>
        All.FirstOrDefault(shortcut => shortcut.Digit == digit)?.Action;

    /// <summary>
    /// What to tell the user about the digits Windows refused to register, or null when
    /// every one of them works.
    /// </summary>
    public static DirectShortcutNotice? UnavailableNotice(IReadOnlyCollection<char> unavailable)
    {
        ArgumentNullException.ThrowIfNull(unavailable);
        var refused = All.Where(shortcut => unavailable.Contains(shortcut.Digit)).ToList();
        if (refused.Count == 0)
        {
            return null;
        }

        var title = refused.Count == 1
            ? $"{refused[0].Text} is unavailable"
            : $"{refused.Count} direct shortcuts are unavailable";
        var keys = Prefix + string.Join(", ", refused.Select(shortcut => shortcut.Digit));
        return new DirectShortcutNotice(
            title,
            $"{keys} · see Settings",
            $"Unavailable: {keys}. Another app is probably using them. Close it, then restart CursorPocket.");
    }
}
