using System.Drawing;
using System.Drawing.Imaging;
using CursorPocket_App;
using CursorPocket.Core.Annotations;
using Windows.ApplicationModel.DataTransfer;

namespace CursorPocket.Tests;

/// <summary>
/// Exercises the real Windows clipboard, so it reads back what a paste would receive
/// rather than asserting which method was called.
/// </summary>
public sealed class CaptureClipboardTests
{
    [Fact]
    public void A_refresh_replaces_the_bare_shot_with_the_marked_up_one() => OnStaThread(() =>
    {
        var clipboard = new CaptureClipboard();
        CopyAndDelete(clipboard, []);
        Assert.Equal(Color.White.ToArgb(), PastedPixel(50, 50).ToArgb());
        Assert.True(clipboard.HoldsCapture, "Being pasted must not look like someone else's copy.");

        // One mark, then a second, then a focus region: each has to reach the next paste.
        var box = new BoxMark
        {
            Id = 1, Colour = new AnnColor(255, 255, 0, 0), StrokeWidth = 6, Rect = new AnnRect(40, 40, 60, 60),
        };
        var second = box with { Id = 2, Rect = new AnnRect(120, 40, 60, 60) };
        var focus = new FocusMark
        {
            Id = 3, Colour = box.Colour, StrokeWidth = 6, Rect = new AnnRect(20, 20, 170, 100),
        };

        RefreshAndDelete(clipboard, [box, second, focus]);

        Assert.Equal(Color.Red.ToArgb(), PastedPixel(40, 70).ToArgb());
        Assert.Equal(Color.Red.ToArgb(), PastedPixel(120, 70).ToArgb());
        Assert.True(PastedPixel(195, 145).R < 140, "The dim outside the focus region was lost.");
        Assert.True(clipboard.HoldsCapture);
    });

    [Fact]
    public void A_refresh_never_replaces_something_copied_since() => OnStaThread(() =>
    {
        var clipboard = new CaptureClipboard();
        CopyAndDelete(clipboard, []);

        var package = new DataPackage();
        package.SetText("copied from another app");
        Clipboard.SetContent(package);
        Clipboard.Flush();

        Assert.False(clipboard.HoldsCapture);
        RefreshAndDelete(clipboard, []);
        Assert.Equal("copied from another app", Wait(Clipboard.GetContent().GetTextAsync().AsTask()));
    });

    [Fact]
    public void Something_copied_while_a_refresh_is_opening_its_file_survives() => OnStaThread(() =>
    {
        var clipboard = new CaptureClipboard();
        CopyAndDelete(clipboard, []);

        WithRender([], path =>
        {
            // The refresh has passed its first check and is waiting on the file; nothing
            // resumes on this thread until Wait, so the copy always lands in the gap.
            var refresh = clipboard.RefreshAsync(path);
            var package = new DataPackage();
            package.SetText("copied in the gap");
            Clipboard.SetContent(package);
            Clipboard.Flush();
            Assert.True(Wait(refresh));
        });

        Assert.Equal("copied in the gap", Wait(Clipboard.GetContent().GetTextAsync().AsTask()));
    });

    private static void CopyAndDelete(CaptureClipboard clipboard, IReadOnlyList<AnnotationMark> marks) =>
        WithRender(marks, path => Assert.True(Wait(clipboard.CopyAsync(path)), $"{clipboard.LastFailure}"));

    private static void RefreshAndDelete(CaptureClipboard clipboard, IReadOnlyList<AnnotationMark> marks) =>
        WithRender(marks, path => Assert.True(Wait(clipboard.RefreshAsync(path)), $"{clipboard.LastFailure}"));

    /// <summary>The file is gone before anything is pasted, exactly as in the editor.</summary>
    private static void WithRender(IReadOnlyList<AnnotationMark> marks, Action<string> use)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.png");
        try
        {
            using var source = new Bitmap(200, 150, PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(source))
            {
                graphics.Clear(Color.White);
            }

            AnnotationExport.Flatten(source, marks, path);
            use(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static Color PastedPixel(int x, int y)
    {
        var reference = Wait(Clipboard.GetContent().GetBitmapAsync().AsTask());
        using var stream = Wait(reference.OpenReadAsync().AsTask());
        using var bitmap = new Bitmap(stream.AsStreamForRead());
        return bitmap.GetPixel(x, y);
    }

    private static T Wait<T>(Task<T> task)
    {
        ((StaContext)SynchronizationContext.Current!).RunUntil(task);
        return task.GetAwaiter().GetResult();
    }

    /// <summary>
    /// Brings awaits back to the thread they started on, as the app's dispatcher does.
    /// Without it they resume on a pool thread, where the clipboard may not be used.
    /// </summary>
    private sealed class StaContext : SynchronizationContext
    {
        private readonly System.Collections.Concurrent.BlockingCollection<Action> _work = [];

        public override void Post(SendOrPostCallback callback, object? state) =>
            _work.Add(() => callback(state));

        public void RunUntil(Task task)
        {
            task.ContinueWith(_ => _work.Add(() => { }), TaskScheduler.Default);
            while (!task.IsCompleted)
            {
                Assert.True(_work.TryTake(out var next, TimeSpan.FromSeconds(20)), "Timed out waiting for the clipboard.");
                next!();
            }
        }
    }

    private static void OnStaThread(Action body)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                SynchronizationContext.SetSynchronizationContext(new StaContext());
                body();
            }
            catch (Exception error)
            {
                failure = error;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        }
    }
}
