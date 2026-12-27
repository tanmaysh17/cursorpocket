namespace CursorPocket.Core.Services;

/// <summary>
/// Waits for the user to let go of Ctrl, Alt, Shift and Win. A global shortcut fires on
/// key down, so a synthetic Ctrl+C sent straight away would reach the source app as
/// Ctrl+Alt+C and copy nothing.
/// </summary>
public static class ModifierKeyRelease
{
    /// <summary>Shift, Ctrl, Alt, left Win, right Win.</summary>
    private static readonly int[] Modifiers = [0x10, 0x11, 0x12, 0x5B, 0x5C];

    public static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(20);
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(2);

    /// <returns>False when a modifier was still down at the limit.</returns>
    public static async Task<bool> WaitAsync(
        Func<int, bool> isDown,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(isDown);
        delay ??= Task.Delay;
        for (var waited = TimeSpan.Zero; Modifiers.Any(isDown); waited += PollInterval)
        {
            if (waited >= Limit)
            {
                return false;
            }
            await delay(PollInterval, cancellationToken);
        }
        return true;
    }
}
