using CursorPocket_App.Services;

namespace CursorPocket_App;

/// <summary>
/// The clipboard as one editor sees it. Every image an editor puts there goes through
/// this, one at a time, so a slower copy can never land on top of a newer one.
/// </summary>
/// <remarks>
/// It also remembers whether the clipboard still holds what the editor put there. That is
/// what lets the image be replaced as marks are added without ever overwriting something
/// the user has copied since, in another application or from the OCR panel.
/// </remarks>
internal sealed class CaptureClipboard
{
    private const int RefreshAttempts = 3;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(120);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private uint? _sequence;

    /// <summary>Why the last write failed, or null if it did not.</summary>
    internal Exception? LastFailure { get; private set; }

    /// <summary>True while nothing else has written to the clipboard since this did.</summary>
    public bool HoldsCapture => _sequence is { } sequence && sequence == CurrentSequence;

    public static uint CurrentSequence => NativeMethods.GetClipboardSequenceNumber();

    /// <summary>
    /// Treats the image already on the clipboard as this editor's own, for an editor that
    /// was opened from it. The sequence is the one read before the image was.
    /// </summary>
    public void Adopt(uint sequence) => _sequence = sequence;

    /// <summary>Puts an image on the clipboard whatever is there. False if it was busy.</summary>
    public async Task<bool> CopyAsync(string path)
    {
        await _gate.WaitAsync();
        try
        {
            return await WriteAsync(path, onlyOverOwnImage: false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Replaces this editor's own image with a newer one, and does nothing if the
    /// clipboard has moved on. False only if the clipboard stayed busy.
    /// </summary>
    public async Task<bool> RefreshAsync(string path)
    {
        await _gate.WaitAsync();
        try
        {
            for (var attempt = 1; HoldsCapture; attempt++)
            {
                if (await WriteAsync(path, onlyOverOwnImage: true))
                {
                    return true;
                }

                if (attempt == RefreshAttempts)
                {
                    return false;
                }

                await Task.Delay(RetryDelay);
            }

            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Flushed so the image outlives CursorPocket, and so the file behind it can be
    /// deleted straight afterwards: without that, quitting the app takes the image back
    /// off the clipboard.
    /// </summary>
    private async Task<bool> WriteAsync(string path, bool onlyOverOwnImage)
    {
        try
        {
            var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(path);
            // Checked here, with nothing awaited before the write below: the user can
            // copy something else while the file is being opened.
            if (onlyOverOwnImage && !HoldsCapture)
            {
                return true;
            }

            var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
            package.SetBitmap(Windows.Storage.Streams.RandomAccessStreamReference.CreateFromFile(file));
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
            _sequence = CurrentSequence;
            Windows.ApplicationModel.DataTransfer.Clipboard.Flush();
            _sequence = CurrentSequence;
            LastFailure = null;
            return true;
        }
        catch (Exception error)
        {
            // Another app can hold the clipboard open, and Flush throws if the
            // clipboard is locked. The capture on disk is unaffected either way.
            LastFailure = error;
            return false;
        }
    }
}
