using System.ComponentModel;
using System.Drawing;
using System.Runtime.InteropServices.WindowsRuntime;
using CursorPocket.Core.Annotations;
using CursorPocket.Core.Diagnostics;
using CursorPocket.Core.Models;
using CursorPocket.Core.Services;
using CursorPocket.Core.Updates;
using CursorPocket_App.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;

namespace CursorPocket_App;

public sealed partial class MainWindow : Window
{
    private CommandPaletteWindow? _palette;
    private VideoPreflightWindow? _preflight;
    private CameraSelfViewWindow? _selfView;
    private NativeCompanionWindow? _companion;
    private RecordingService? _subscribedRecording;
    private MouseActivityService? _mouseActivity;
    private System.Windows.Forms.NotifyIcon? _tray;
    private System.Windows.Forms.ContextMenuStrip? _trayMenu;
    private System.Windows.Forms.ToolStripMenuItem? _companionTrayItem;
    private Icon? _trayReadyIcon;
    private Icon? _trayRecordingIcon;
    private long _lastSourceWindow;
    private (CaptureBounds Bounds, int? OutputIndex)? _displayTarget;
    private CaptureBounds? _lastRegion;
    private bool _openLibraryAfterPaletteCloses;
    private bool _quitting;
    private int _activeEditors;
    private int _activeCaptureOperations;
    private bool _regionSelectorOpen;
    private bool _videoStarting;

    // One of each capture surface, built ahead of time while the app is idle, so a
    // screenshot does not pay for constructing a window. Each is used once and closed;
    // the replacement is built after the surface it replaced has gone.
    private RegionSelectorWindow? _spareSelector;
    private AnnotationWindow? _spareEditor;
    private bool _warmQueued;

    /// <summary>
    /// The desktop, frozen on a worker thread as soon as screenshot mode opens. Choosing
    /// a region then shows the selector over a frame that is already there, instead of
    /// spending the grab — the largest remaining cost of a region shot — after the key.
    /// </summary>
    private Task<FrozenDesktop?>? _prefreeze;

    /// <summary>
    /// Past this a frame frozen at screenshot mode is stale enough to notice, and the
    /// selector freezes a fresh one.
    /// </summary>
    private static readonly TimeSpan PrefreezeLimit = TimeSpan.FromSeconds(2);
    private readonly ReceiptCoordinator _receipts;
    private readonly DispatcherTimer _pendingUpdateTimer;
    private ApplicationUpdateInfo? _pendingUpdate;
    private bool _automaticUpdatesEnabled;

    // Pins are held only for their lifetime and never restored after a restart: a window
    // that reappears after a reboot with no explanation is exactly the unexplained
    // floating widget the anti-references warn against. The Library holds the durable copy.
    private readonly List<PinnedCaptureWindow> _pins = [];

    public MainWindow()
    {
        InitializeComponent();
        App.Theme.Register(this, Root, SurfaceRole.Persistent);
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        AppWindow.SetIcon(iconPath);
        AppWindow.SetTaskbarIcon(iconPath);
        AppWindow.SetTitleBarIcon(iconPath);
        WindowPlacement.ResizeInDips(this, 1100, 760);
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = 720;
            presenter.PreferredMinimumHeight = 540;
        }
        RestoreGeometry();
        AppWindow.Closing += AppWindow_Closing;
        var initialPage = OnboardingFlow.ShouldPresent(
            App.Services.Settings.OnboardingVersion,
            App.StartedInBackground)
            ? typeof(OnboardingPage)
            : typeof(MainPage);
        RootFrame.Navigate(initialPage);
        InitializeCommandPalette();
        InitializeCompanion();
        InitializeTray();
        App.Theme.ThemeChanged += Theme_ThemeChanged;
        SubscribeToRecordingState();
        _receipts = new ReceiptCoordinator(ShowLibrary);
        InitializeDirectShortcuts();
        _pendingUpdateTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _pendingUpdateTimer.Tick += (_, _) => TryShowPendingUpdate();
        _automaticUpdatesEnabled = App.Services.Settings.AutomaticallyCheckForUpdates;
        App.Services.SettingsChanged += Services_SettingsChanged;
        App.Services.Updates.UpdateAvailable += Updates_UpdateAvailable;
        ScheduleWarmSurfaces(TimeSpan.FromSeconds(3));
        App.Services.Updates.StateChanged += Updates_StateChanged;
        App.Services.Updates.ScheduleAutomaticCheck();
        if (App.Services.Updates.ConsumePendingUpdateResult() is { } updateError)
        {
            DispatcherQueue.TryEnqueue(() => ShowError("The update did not finish", updateError));
        }
    }

    public void ShowLibrary()
    {
        AppWindow.Show(true);
        var page = EnsureMainPage();
        page?.NavigateTo("library");
        _ = page?.EnsureLibraryLoadedAsync();
        ActivateMainWindow();
    }

    public void ShowSettings()
    {
        AppWindow.Show(true);
        var page = EnsureMainPage();
        page?.NavigateTo("settings");
        _ = page?.EnsureLibraryLoadedAsync();
        ActivateMainWindow();
    }

    public void ShowOnboarding()
    {
        AppWindow.Show(true);
        if (RootFrame.Content is not OnboardingPage)
        {
            RootFrame.Navigate(typeof(OnboardingPage));
        }
        ActivateMainWindow();
    }

    public async Task CompleteOnboardingAsync(
        bool startWithWindows,
        bool showCompanion,
        bool openCommandMode = false)
    {
        await App.Services.UpdateAsync(settings => settings with
        {
            OnboardingSeen = true,
            OnboardingVersion = OnboardingFlow.CurrentVersion,
            StartWithWindows = startWithWindows,
            CursorCompanionMode = showCompanion
                ? settings.CursorCompanionMode == "off" ? "while-moving" : settings.CursorCompanionMode
                : "off",
        });
        RootFrame.Navigate(typeof(MainPage));
        if (RootFrame.Content is MainPage page)
        {
            page.NavigateTo("capture");
        }
        ActivateMainWindow();
        if (openCommandMode)
        {
            // Let the persistent page settle before placing the real transient
            // command surface above it. The user leaves onboarding in the product,
            // not in a disconnected tutorial simulation.
            DispatcherQueue.TryEnqueue(() => ShowCommandPalette());
        }
    }

    private MainPage? EnsureMainPage()
    {
        if (RootFrame.Content is not MainPage)
        {
            RootFrame.Navigate(typeof(MainPage));
        }
        return RootFrame.Content as MainPage;
    }

    private void ActivateMainWindow() => WindowPlacement.ForceForeground(this);

    public void ShowCommandPalette(string? initialMode = null)
    {
        var source = App.Services.Context.SnapshotForegroundWindow();
        if (source != 0)
        {
            _lastSourceWindow = source;
        }
        SnapshotDisplayTarget();
        _palette!.Show(_lastSourceWindow, initialMode);
    }

    /// <summary>
    /// Remembers which screen the user was on when they asked for CursorPocket. It
    /// cannot be resolved later from the pointer: by the time Start is pressed the
    /// pointer is over the preflight window, which Windows may have opened on
    /// another display.
    /// </summary>
    private void SnapshotDisplayTarget() => _displayTarget = WindowPlacement.DisplayTargetUnderPointer();

    private void InitializeCommandPalette()
    {
        _palette = new CommandPaletteWindow();
        _palette.CommandRequested += Palette_CommandRequested;
        _palette.ScreenshotModeEntered += (_, _) => BeginPrefreeze();
        _palette.PaletteHidden += (_, _) =>
        {
            // After the command that hid the palette has had its turn: a region command
            // takes the frame synchronously, and anything else leaves it to be dropped.
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, ReleasePrefreeze);
            if (_openLibraryAfterPaletteCloses)
            {
                _openLibraryAfterPaletteCloses = false;
                ShowLibrary();
            }
        };
    }

    private void InitializeDirectShortcuts()
    {
        App.Services.DirectCaptureKeys.Invoked += (_, eventArgs) =>
        {
            // Read at the key press, before anything of CursorPocket's can take focus.
            var source = App.Services.Context.SnapshotForegroundWindow();
            App.DispatcherQueue.TryEnqueue(async () => await RunDirectCaptureAsync((char)eventArgs.Key, source));
        };
        if (DirectCaptureShortcuts.UnavailableNotice(App.Services.UnavailableDirectShortcuts) is { } notice)
        {
            DispatcherQueue.TryEnqueue(() => _receipts.Show(new ReceiptRequest(
                null,
                notice.Title,
                notice.Detail,
                LifetimeOverride: TimeSpan.FromSeconds(10),
                VisualKind: ReceiptVisualKind.Error)));
        }
    }

    /// <summary>
    /// Runs a Ctrl+Alt+digit capture through the same dispatch as command mode, without
    /// showing it.
    /// </summary>
    private async Task RunDirectCaptureAsync(char digit, long source)
    {
        if (_quitting || DirectCaptureShortcuts.ActionFor(digit) is not { } command)
        {
            return;
        }
        try
        {
            var session = App.Services.RecordingSession;
            var videoActive = _videoStarting || (session.IsActive && session.IsVideo);
            switch (DirectCapturePolicy.Decide(
                command,
                _regionSelectorOpen,
                videoSetupOpen: _preflight is not null,
                videoActive,
                audioActive: session.IsActive && !videoActive))
            {
                case DirectCaptureDecision.Ignore:
                    return;
                case DirectCaptureDecision.ShowVideoSetup:
                    ShowVideoPreflight();
                    return;
                case DirectCaptureDecision.RecordingInProgress:
                    ShowError("A recording is already running", "Finish it before starting another.");
                    return;
            }

            _palette!.DismissForDirectCapture();
            if (source != 0)
            {
                _lastSourceWindow = source;
            }
            SnapshotDisplayTarget();
            await RunCaptureCommandAsync(command, _lastSourceWindow);
        }
        catch (Exception error)
        {
            ShowError("The capture did not start", error.Message);
        }
    }

    public void ShowVideoPreflight()
    {
        if (_preflight is not null)
        {
            _preflight.Activate();
            return;
        }
        var source = App.Services.Context.SnapshotForegroundWindow();
        if (source != 0)
        {
            _lastSourceWindow = source;
        }
        // Opened straight from the tray rather than through command mode, so the
        // pointer is still on the screen the user means.
        _displayTarget ??= WindowPlacement.DisplayTargetUnderPointer();
        var target = _displayTarget.Value;
        _preflight = new VideoPreflightWindow(_lastSourceWindow, target.Bounds, target.OutputIndex);
        _preflight.RecordingRequested += async (_, options) => await StartVideoAsync(options);
        _preflight.Closed += (_, _) =>
        {
            _preflight = null;
            App.Services.Context.RestoreFocus(_lastSourceWindow);
        };
        _preflight.Activate();
    }

    /// <summary>
    /// Opens one deterministic surface for installed-build visual and accessibility
    /// review. Normal activation never calls this path.
    /// </summary>
    public async Task ShowQaSurfaceAsync(string surface)
    {
        var scenario = surface.Trim().ToLowerInvariant();
        var page = RootFrame.Content as MainPage;
        switch (scenario)
        {
            case "library":
                ShowLibrary();
                break;
            case "capture":
                AppWindow.Show(true);
                page?.NavigateTo("capture");
                ActivateMainWindow();
                break;
            case "settings":
                ShowSettings();
                break;
            case "feedback":
                AppWindow.Show(true);
                page?.NavigateTo("feedback");
                ActivateMainWindow();
                break;
            case "onboarding":
            case "welcome":
                ShowOnboarding();
                break;
            case "command":
            case "command-root":
                AppWindow.Hide();
                ShowCommandPalette();
                break;
            case "screenshot":
            case "screenshot-chooser":
                AppWindow.Hide();
                ShowCommandPalette("screenshot");
                break;
            case "video":
            case "video-preflight":
                AppWindow.Hide();
                ShowVideoPreflight();
                break;
            case "annotation":
                AppWindow.Hide();
                await AnnotateFileAsync(CreateQaFixture());
                break;
            case "receipt":
                AppWindow.Hide();
                _receipts.Show(new ReceiptRequest(CreateQaRecord(CreateQaFixture()), "Screenshot saved", "Copied to the clipboard"));
                break;
            case "error-receipt":
                AppWindow.Hide();
                ShowError("Camera is unavailable", "Screen recording is still available without the camera.");
                break;
            case "pin":
                AppWindow.Hide();
                var fixture = CreateQaFixture();
                PinCapture(CreateQaRecord(fixture), fixture);
                break;
            case "hud":
                AppWindow.Hide();
                RecordingHudWindow.ShowForAudio("QA microphone", _ => Task.CompletedTask);
                break;
            default:
                ShowLibrary();
                break;
        }
    }

    private static string CreateQaFixture()
    {
        var path = Path.Combine(Path.GetTempPath(), "CursorPocket-surface-fixture.png");
        if (File.Exists(path)) return path;
        using var bitmap = new Bitmap(1280, 720);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.Clear(Color.FromArgb(238, 241, 236));
        using var line = new Pen(Color.FromArgb(39, 179, 106), 6);
        graphics.DrawRectangle(line, 72, 72, 1136, 576);
        using var heading = new Font("Segoe UI Variable Display", 42, FontStyle.Bold);
        using var body = new Font("Segoe UI Variable Text", 22, FontStyle.Regular);
        using var ink = new SolidBrush(Color.FromArgb(24, 31, 27));
        graphics.DrawString("CursorPocket review fixture", heading, ink, 112, 128);
        graphics.DrawString("A deterministic canvas for annotation, pin, and receipt states.", body, ink, 116, 210);
        graphics.DrawLine(line, 116, 310, 560, 520);
        graphics.DrawEllipse(line, 690, 300, 300, 210);
        bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Png);
        return path;
    }

    private static CaptureRecord CreateQaRecord(string path) => new()
    {
        Id = "qa-surface",
        Kind = "screenshot",
        CreatedAt = DateTimeOffset.Now.ToString("O"),
        RelativePath = path,
        Preview = "CursorPocket review fixture",
    };

    public async Task ToggleAudioRecordingAsync()
    {
        Interlocked.Increment(ref _activeCaptureOperations);
        try
        {
            if (App.Services.RecordingSession.IsActive && !App.Services.RecordingSession.IsVideo)
            {
                var record = await App.Services.RecordingSession.FinishAsync();
                if (record is not null)
                {
                    ShowReceipt(record, "Audio note saved");
                }
                return;
            }
            var microphones = App.Services.Recording.GetMicrophones();
            var microphone = CursorPocket.Core.Services.MediaDeviceSelector.SelectRemembered(microphones, App.Services.Settings.VideoMicrophoneName);
            App.Services.Context.RestoreFocus(_lastSourceWindow);
            await App.Services.RecordingSession.StartAudioAsync(microphone?.Id);
            RecordingHudWindow.ShowForAudio(
                microphone?.Name ?? "Default microphone",
                async discard =>
                {
                    CaptureRecord? record = null;
                    if (discard) await App.Services.RecordingSession.DiscardAsync();
                    else record = await App.Services.RecordingSession.FinishAsync();
                    if (record is not null) ShowReceipt(record, "Audio note saved");
                    else ShowError(discard ? "Audio note discarded" : "Audio note was not saved", "No file was created.");
                });
        }
        catch (Exception error)
        {
            ShowError("Audio did not start", error.Message);
        }
        finally
        {
            Interlocked.Decrement(ref _activeCaptureOperations);
        }
    }

    public async Task CaptureTextAsync()
    {
        Interlocked.Increment(ref _activeCaptureOperations);
        var source = _lastSourceWindow != 0 ? _lastSourceWindow : App.Services.Context.SnapshotForegroundWindow();
        try
        {
            var text = await App.Services.Context.ReadSelectedTextAsync(source);
            if (string.IsNullOrWhiteSpace(text))
            {
                ShowError("Nothing was captured", "Highlight text in another app, then open CursorPocket and press T.");
                return;
            }
            var record = await App.Services.CaptureStore.SaveTextAsync(text);
            ShowReceipt(record, "Text snippet saved");
        }
        catch (Exception error)
        {
            ShowError("Text was not saved", error.Message);
        }
        finally
        {
            App.Services.Context.RestoreFocus(source);
            Interlocked.Decrement(ref _activeCaptureOperations);
        }
    }

    public async Task CaptureLinkAsync()
    {
        Interlocked.Increment(ref _activeCaptureOperations);
        var source = _lastSourceWindow != 0 ? _lastSourceWindow : App.Services.Context.SnapshotForegroundWindow();
        try
        {
            var link = await App.Services.Context.ReadBrowserLinkAsync(source);
            if (string.IsNullOrWhiteSpace(link))
            {
                ShowError("No web page found", "CursorPocket saves a link only when Chrome, Edge, Firefox, Brave, Vivaldi, or Opera is active.");
                return;
            }
            var record = await App.Services.CaptureStore.SaveLinkAsync(link);
            ShowReceipt(record, "Web link saved");
        }
        catch (Exception error)
        {
            ShowError("Link was not saved", error.Message);
        }
        finally
        {
            App.Services.Context.RestoreFocus(source);
            Interlocked.Decrement(ref _activeCaptureOperations);
        }
    }

    private async void Palette_CommandRequested(object? sender, CaptureActionId command)
    {
        var source = sender is CommandPaletteWindow palette ? palette.SourceWindow : _lastSourceWindow;
        _lastSourceWindow = source;
        if (command == CaptureActionId.Library)
        {
            // Showing a persistent window from the palette's close callback
            // avoids Windows reactivating the source after we show Library.
            _openLibraryAfterPaletteCloses = true;
            return;
        }
        await RunCaptureCommandAsync(command, source);
    }

    /// <summary>
    /// The one dispatch from a capture command to its flow, shared by command mode and
    /// the direct shortcuts so the two cannot drift apart.
    /// </summary>
    private async Task RunCaptureCommandAsync(CaptureActionId command, long source)
    {
        switch (command)
        {
            case CaptureActionId.Video: ShowVideoPreflight(); break;
            case CaptureActionId.RepeatVideo: await StartVideoAsync(BuildRememberedVideoOptions()); break;
            case CaptureActionId.Audio: await ToggleAudioRecordingAsync(); break;
            case CaptureActionId.Text: await CaptureTextAsync(); break;
            case CaptureActionId.Link: await CaptureLinkAsync(); break;
            case CaptureActionId.Display:
                await CaptureScreenshotAsync(() => App.Services.Screenshots.BeginDisplayAsync(), CaptureTimeline.Start("display"));
                break;
            case CaptureActionId.AllDisplays:
                await CaptureScreenshotAsync(() => App.Services.Screenshots.BeginAllDisplaysAsync(), CaptureTimeline.Start("all-displays"));
                break;
            case CaptureActionId.Window:
                await CaptureScreenshotAsync(() => App.Services.Screenshots.BeginWindowAsync(source), CaptureTimeline.Start("window"));
                break;
            case CaptureActionId.Region:
            {
                var timeline = CaptureTimeline.Start("region");
                var frozen = await TakePrefreezeAsync();
                SelectRegion(
                    async selected => await CaptureScreenshotAsync(
                        () => selected.Snapshot is { } snapshot
                            ? App.Services.Screenshots.BeginFromSnapshotAsync(snapshot, selected.SnapshotLeft, selected.SnapshotTop, selected.Bounds)
                            : App.Services.Screenshots.BeginRegionAsync(selected.Bounds),
                        timeline),
                    timeline,
                    frozen);
                break;
            }
            case CaptureActionId.PreviousRegion:
                if (_lastRegion is null) ShowError("No previous region", "Capture a region once and CursorPocket will remember it.");
                else await CaptureScreenshotAsync(() => App.Services.Screenshots.BeginRegionAsync(_lastRegion), CaptureTimeline.Start("previous-region"));
                break;
        }
    }

    /// <summary>
    /// Opens the editor on the shot's pixels the moment they are in memory. The PNG is
    /// still being encoded and written when the editor appears, and the clipboard copy
    /// follows as soon as it lands — neither is on the path between the key press and an
    /// editor that takes input any more. That path used to encode, write, re-read and
    /// decode the image twice, and flush the clipboard, before building the window.
    /// </summary>
    private async Task CaptureScreenshotAsync(Func<Task<ScreenshotFrame>> begin, CaptureTimeline? timeline = null)
    {
        Interlocked.Increment(ref _activeCaptureOperations);
        try
        {
            var frame = await begin();
            timeline?.Mark("pixels");
            var copiedFromEditor = false;
            var editor = OpenEditor(
                frame.Committed,
                frame.Path,
                AnnotationOrigin.FreshCapture,
                frame: frame,
                timeline: timeline);
            editor.CopyRequested += (_, _) => copiedFromEditor = true;
            timeline?.Mark("editor-shown");

            // Pasteable as soon as the file exists, without ever holding the editor back.
            var clipboard = CopyWhenCommittedAsync(frame, () => copiedFromEditor, timeline);
            if (timeline is not null)
            {
                _ = WriteTimelineAsync(timeline, editor.Ready, clipboard);
            }
        }
        catch (Exception error)
        {
            ShowError("Screenshot failed", error.Message);
        }
        finally
        {
            Interlocked.Decrement(ref _activeCaptureOperations);
        }
    }

    /// <summary>
    /// Puts a fresh shot on the clipboard once its PNG is on disk. Null when the user
    /// already copied from the editor first — their marked-up copy must not be replaced
    /// by the plain one arriving a moment later.
    /// </summary>
    private async Task<bool?> CopyWhenCommittedAsync(ScreenshotFrame frame, Func<bool> copiedFromEditor, CaptureTimeline? timeline)
    {
        try
        {
            await frame.Committed;
        }
        catch (Exception error)
        {
            ShowError("The screenshot was not saved", error.Message);
            return false;
        }

        timeline?.Mark("committed");
        if (copiedFromEditor())
        {
            return null;
        }

        var copied = await CopyImageToClipboardAsync(frame.Path);
        timeline?.Mark("clipboard");
        if (!copied)
        {
            // The one receipt on the screenshot path, and only when something went
            // wrong: the editor itself is the confirmation that the shot was taken.
            ShowClipboardBusy("Screenshot saved · clipboard was busy", "Paste will not work until you copy from the editor.");
        }

        return copied;
    }

    /// <summary>Appends one capture's step timings to the local perf log.</summary>
    private static async Task WriteTimelineAsync(CaptureTimeline timeline, Task ready, Task clipboard)
    {
        await ready;
        timeline.Mark("editor-ready");
        try
        {
            await clipboard;
        }
        catch (Exception)
        {
            // A failed save is reported elsewhere; the timings are still worth keeping.
        }

        var line = timeline.Complete(DateTimeOffset.Now);
        if (line is null)
        {
            return;
        }

        try
        {
            var directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CursorPocket");
            Directory.CreateDirectory(directory);
            await File.AppendAllTextAsync(Path.Combine(directory, "perf.log"), line + Environment.NewLine);
        }
        catch (Exception)
        {
            // Measurement must never interfere with a capture.
        }
    }

    /// <summary>
    /// Builds the spare region selector and editor. Each is built in its own
    /// low-priority turn so input can be handled between the two. Building ahead is
    /// purely an optimisation: if a spare is missing, the capture path builds its own
    /// window exactly as it always did.
    /// <para>
    /// Replacements are built as soon as the editor that used a spare is up, not once
    /// it closes: shots are often taken back to back, and waiting for the close left the
    /// next capture to build both windows on its own critical path. The one moment that
    /// is avoided is a held mouse button — a window build mid-stroke is a visible hitch
    /// in the mark being drawn — so the build waits for the button to come up.
    /// </para>
    /// </summary>
    private void ScheduleWarmSurfaces(TimeSpan? delay = null)
    {
        if (_warmQueued || _quitting)
        {
            return;
        }

        _warmQueued = true;
        _ = WarmAsync(delay ?? WarmDelay);

        async Task WarmAsync(TimeSpan wait)
        {
            // Let whatever just appeared or closed finish its first frames, so building
            // the next window never competes with it.
            await Task.Delay(wait);
            while (!_quitting && MouseButtonHeld())
            {
                await Task.Delay(WarmDelay);
            }

            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                if (!_quitting && _spareSelector is null && !_regionSelectorOpen)
                {
                    try { _spareSelector = new RegionSelectorWindow(); } catch (Exception) { }
                }

                DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
                {
                    _warmQueued = false;
                    if (!_quitting && _spareEditor is null)
                    {
                        try { _spareEditor = new AnnotationWindow(); } catch (Exception) { }
                    }
                });
            });
        }
    }

    /// <summary>
    /// Long enough for a surface that has just been shown or closed to paint, short
    /// enough that a spare is back before a deliberate second capture.
    /// </summary>
    private static readonly TimeSpan WarmDelay = TimeSpan.FromMilliseconds(250);

    private static bool MouseButtonHeld() =>
        (NativeMethods.GetAsyncKeyState(NativeMethods.VkLButton) & 0x8000) != 0
        || (NativeMethods.GetAsyncKeyState(NativeMethods.VkRButton) & 0x8000) != 0;

    private void BeginPrefreeze()
    {
        ReleasePrefreeze();
        var desktop = DesktopSnapshot.VirtualDesktop();
        _prefreeze = Task.Run<FrozenDesktop?>(() =>
        {
            try
            {
                return DesktopSnapshot.Freeze(desktop);
            }
            catch (Exception)
            {
                // Purely ahead-of-time work; the selector freezes its own frame instead.
                return null;
            }
        });
    }

    /// <summary>
    /// Claims the frame frozen at screenshot mode. Waits if it is still being taken —
    /// a grab already under way finishes sooner than a new one would.
    /// </summary>
    private async Task<FrozenDesktop?> TakePrefreezeAsync()
    {
        var pending = _prefreeze;
        _prefreeze = null;
        if (pending is null)
        {
            return null;
        }

        var frozen = await pending;
        if (frozen is not null && frozen.Age > PrefreezeLimit)
        {
            frozen.Dispose();
            return null;
        }

        return frozen;
    }

    private void ReleasePrefreeze()
    {
        var pending = _prefreeze;
        _prefreeze = null;
        pending?.ContinueWith(
            completed =>
            {
                if (completed.IsCompletedSuccessfully)
                {
                    completed.Result?.Dispose();
                }
            },
            TaskScheduler.Default);
    }

    /// <summary>
    /// Replaces the spares once this editor is interactive, so a second capture taken
    /// while it is still open — or right after it closes — finds them already built.
    /// </summary>
    private async Task WarmWhenReadyAsync(Task ready)
    {
        try
        {
            await ready;
        }
        catch (Exception)
        {
            // The editor's Closed still schedules the warm-up.
        }

        ScheduleWarmSurfaces();
    }

    private AnnotationWindow TakeEditor()
    {
        var editor = _spareEditor ?? new AnnotationWindow();
        _spareEditor = null;
        return editor;
    }

    private RegionSelectorWindow TakeSelector()
    {
        var selector = _spareSelector ?? new RegionSelectorWindow();
        _spareSelector = null;
        return selector;
    }

    /// <summary>Asks for an image on disk and opens the editor on a copy of it.</summary>
    private async Task PickImageToAnnotateAsync()
    {
        Interlocked.Increment(ref _activeCaptureOperations);
        try
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker();
            foreach (var extension in new[] { ".png", ".jpg", ".jpeg", ".bmp", ".gif" })
            {
                picker.FileTypeFilter.Add(extension);
            }

            // An unpackaged window has to be handed to the picker explicitly.
            WinRT.Interop.InitializeWithWindow.Initialize(
                picker,
                WinRT.Interop.WindowNative.GetWindowHandle(this));

            var file = await picker.PickSingleFileAsync();
            if (file is not null)
            {
                await AnnotateFileAsync(file.Path);
            }
        }
        catch (Exception error)
        {
            ShowError("That image could not be opened", error.Message);
        }
        finally
        {
            Interlocked.Decrement(ref _activeCaptureOperations);
        }
    }

    /// <summary>
    /// Opens the editor on a capture that already exists — from the Library, from a
    /// receipt, or from a pin. Saving writes an edited copy rather than replacing it,
    /// because a capture the user kept is an artifact they chose.
    /// </summary>
    public void AnnotateExisting(CaptureRecord record)
    {
        if (record.CaptureKind != CaptureKind.Screenshot)
        {
            ShowError("Only screenshots can be marked up", "This capture is not an image.");
            return;
        }

        var path = App.Services.Library.GetAbsolutePath(record);
        if (!File.Exists(path))
        {
            ShowError("That screenshot is missing", "The file is no longer where the index expects it.");
            return;
        }

        OpenEditor(Task.FromResult(record), path, AnnotationOrigin.ExistingCapture);
    }

    /// <summary>Opens the editor on whatever image is on the clipboard.</summary>
    public async Task AnnotateClipboardAsync()
    {
        Interlocked.Increment(ref _activeCaptureOperations);
        try
        {
            var content = Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();
            if (!content.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.Bitmap))
            {
                ShowError("Nothing to mark up", "The clipboard has no image on it.");
                return;
            }

            var reference = await content.GetBitmapAsync();
            using var stream = await reference.OpenReadAsync();
            var reservation = App.Services.CaptureStore.Reserve(CaptureKind.Screenshot, ".png");

            var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(stream);
            using var software = await decoder.GetSoftwareBitmapAsync();
            using (var file = File.Create(reservation.AbsolutePath))
            {
                using var output = file.AsRandomAccessStream();
                var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(
                    Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId,
                    output);
                encoder.SetSoftwareBitmap(software);
                await encoder.FlushAsync();
            }

            var record = await App.Services.CaptureStore.RegisterExistingAsync(
                CaptureKind.Screenshot,
                reservation.AbsolutePath,
                $"Screenshot · {software.PixelWidth} × {software.PixelHeight}",
                new Dictionary<string, object?>
                {
                    ["width"] = software.PixelWidth,
                    ["height"] = software.PixelHeight,
                    ["source"] = "clipboard",
                });

            OpenEditor(Task.FromResult(record), reservation.AbsolutePath, AnnotationOrigin.FreshCapture);
        }
        catch (Exception error)
        {
            ShowError("The clipboard image could not be opened", error.Message);
        }
        finally
        {
            Interlocked.Decrement(ref _activeCaptureOperations);
        }
    }

    /// <summary>
    /// Opens the editor on an image already on disk. The file is copied into the capture
    /// folder first, so marking it up never writes over something outside CursorPocket's
    /// own tree.
    /// </summary>
    public async Task AnnotateFileAsync(string sourcePath)
    {
        Interlocked.Increment(ref _activeCaptureOperations);
        try
        {
            if (!File.Exists(sourcePath))
            {
                ShowError("That file is missing", sourcePath);
                return;
            }

            int width;
            int height;
            using (var probe = new System.Drawing.Bitmap(sourcePath))
            {
                width = probe.Width;
                height = probe.Height;
            }

            var record = await App.Services.CaptureStore.ImportFileAsync(
                CaptureKind.Screenshot,
                sourcePath,
                $"Screenshot · {width} × {height}",
                new Dictionary<string, object?> { ["width"] = width, ["height"] = height });

            OpenEditor(Task.FromResult(record), App.Services.Library.GetAbsolutePath(record), AnnotationOrigin.FreshCapture);
        }
        catch (Exception error)
        {
            ShowError("That image could not be opened", error.Message);
        }
        finally
        {
            Interlocked.Decrement(ref _activeCaptureOperations);
        }
    }

    /// <summary>
    /// The one place an editor is constructed and wired. Activation differs by origin: a
    /// fresh capture needs ForceForeground because a transient surface has just hidden
    /// itself and the source app still owns the foreground lock, whereas an editor opened
    /// from the Library comes from a window that already has focus.
    ///
    /// No outcome of the editor produces a success receipt. The user has just been
    /// looking at the full-resolution image, so a thumbnail card telling them it was
    /// saved adds nothing; only a problem (a busy clipboard, a failed write) is announced.
    /// </summary>
    private AnnotationWindow OpenEditor(
        Task<CaptureRecord> record,
        string path,
        AnnotationOrigin origin,
        ScreenshotFrame? frame = null,
        CaptureTimeline? timeline = null)
    {
        timeline?.Mark(_spareEditor is null ? "editor-cold" : "editor-spare");
        var editor = TakeEditor();
        timeline?.Mark("editor-taken");
        try
        {
            editor.Open(path, origin, frame, timeline);
        }
        catch
        {
            editor.Close();
            throw;
        }

        Interlocked.Increment(ref _activeEditors);
        _ = WarmWhenReadyAsync(editor.Ready);
        editor.Closed += (_, _) =>
        {
            Interlocked.Decrement(ref _activeEditors);
            ScheduleWarmSurfaces();
        };

        editor.CopyRequested += async (_, temporary) =>
        {
            try
            {
                if (!await CopyImageToClipboardAsync(temporary))
                {
                    ShowError("Copy did not finish", "The clipboard was busy. The original capture is unchanged.");
                }
            }
            finally { try { File.Delete(temporary); } catch (IOException) { } }
        };
        editor.SavedAsNewCapture += async (_, temporary) => await RegisterEditedCopyAsync(temporary);
        editor.Discarded += async (_, _) => await DiscardCaptureAsync(record, path);
        editor.PinExportRequested += async (_, temporary) => await RegisterEditedCopyAndPinAsync(temporary);
        editor.Saved += async (_, _) =>
        {
            // The editor only raises Saved after the capture's own commit has finished.
            await record;
            var copied = await CopyImageToClipboardAsync(path);
            if (!copied)
            {
                ShowClipboardBusy("Saved, but the clipboard was busy", "The screenshot is on disk. Copy it from the Library to paste it.");
            }
        };

        if (origin == AnnotationOrigin.FreshCapture)
        {
            editor.AppWindow.Show(true);
            timeline?.Mark("editor-show");
            WindowPlacement.ForceForeground(editor);
            timeline?.Mark("editor-foreground");
        }
        else
        {
            editor.Activate();
        }

        return editor;
    }

    /// <summary>
    /// Leaves a saved capture on screen. Only ever from an explicit action — a pin the user
    /// did not ask for is the unexplained floating widget the anti-references warn against.
    /// </summary>
    private void PinCapture(CaptureRecord record, string path)
    {
        // Deferred one turn: the editor saves on the same gesture, and the pin has to read
        // the finished file rather than the one being written over.
        App.DispatcherQueue.TryEnqueue(() =>
        {
            var pin = PinnedCaptureWindow.TryShow(record, path, _pins.Count);
            if (pin is null)
            {
                return;
            }

            pin.EditRequested += (_, pinned) => AnnotateExisting(pinned);
            pin.Closed += (_, _) => _pins.Remove(pin);
            _pins.Add(pin);
        });
    }

    /// <summary>
    /// Takes a finished PNG the editor wrote and makes it a capture of its own, leaving the
    /// one it was edited from untouched. Used when a crop, a cut, or a backdrop changed the
    /// dimensions: those delete pixels, and a save overwrites rather than deleting, so
    /// there would be no Recycle Bin copy to fall back on.
    /// </summary>
    private async Task RegisterEditedCopyAsync(string temporaryPath)
    {
        Interlocked.Increment(ref _activeCaptureOperations);
        try
        {
            var reservation = App.Services.CaptureStore.Reserve(CaptureKind.Screenshot, ".png");
            File.Move(temporaryPath, reservation.AbsolutePath, true);

            int width;
            int height;
            using (var bitmap = new System.Drawing.Bitmap(reservation.AbsolutePath))
            {
                width = bitmap.Width;
                height = bitmap.Height;
            }

            var record = await App.Services.CaptureStore.RegisterExistingAsync(
                CaptureKind.Screenshot,
                reservation.AbsolutePath,
                $"Screenshot · {width} × {height}",
                new Dictionary<string, object?> { ["width"] = width, ["height"] = height });

            var copied = await CopyImageToClipboardAsync(reservation.AbsolutePath);
            if (!copied)
            {
                ShowClipboardBusy("Edited copy saved, but the clipboard was busy", "The copy is on disk. Copy it from the Library to paste it.");
            }
        }
        catch (Exception error)
        {
            ShowError("The edited copy was not saved", error.Message);
        }
        finally
        {
            Interlocked.Decrement(ref _activeCaptureOperations);
        }
    }

    private async Task RegisterEditedCopyAndPinAsync(string temporaryPath)
    {
        Interlocked.Increment(ref _activeCaptureOperations);
        try
        {
            var reservation = App.Services.CaptureStore.Reserve(CaptureKind.Screenshot, ".png");
            File.Move(temporaryPath, reservation.AbsolutePath, true);
            using var bitmap = new System.Drawing.Bitmap(reservation.AbsolutePath);
            var record = await App.Services.CaptureStore.RegisterExistingAsync(
                CaptureKind.Screenshot,
                reservation.AbsolutePath,
                $"Screenshot · {bitmap.Width} × {bitmap.Height}",
                new Dictionary<string, object?> { ["width"] = bitmap.Width, ["height"] = bitmap.Height });
            // The pin itself is the confirmation; a receipt beside it would be a second card.
            PinCapture(record, reservation.AbsolutePath);
        }
        catch (Exception error)
        {
            try { File.Delete(temporaryPath); } catch (IOException) { }
            ShowError("The pin was not created", error.Message);
        }
        finally
        {
            Interlocked.Decrement(ref _activeCaptureOperations);
        }
    }

    /// <summary>
    /// Throws a capture away: to the Recycle Bin, never a hard delete, and out of the
    /// index. The file was already written before the editor opened, so discarding is the
    /// only way to undo having taken the shot at all.
    /// </summary>
    private async Task DiscardCaptureAsync(Task<CaptureRecord> pending, string path)
    {
        Interlocked.Increment(ref _activeCaptureOperations);
        try
        {
            // A fresh shot may still be on its way to the disk; it has to land before it
            // can go to the Recycle Bin and out of the index.
            var record = await pending;
            if (File.Exists(path))
            {
                Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(
                    path,
                    Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                    Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
            }

            await App.Services.CaptureStore.RemoveFromIndexAsync(record.Id);
            ShowError("Screenshot discarded", "It is in the Recycle Bin if you want it back.");
        }
        catch (Exception error)
        {
            ShowError("The screenshot was not discarded", error.Message);
        }
        finally
        {
            Interlocked.Decrement(ref _activeCaptureOperations);
        }
    }

    /// <summary>
    /// Shows the region selector. The callback owns the selection's desktop frame and
    /// must dispose it.
    /// </summary>
    private void SelectRegion(
        Func<SelectedRegion, Task> callback,
        CaptureTimeline? timeline = null,
        FrozenDesktop? frozen = null)
    {
        timeline?.Mark(_spareSelector is null ? "selector-cold" : "selector-spare");
        var selector = TakeSelector();
        timeline?.Mark("selector-taken");
        _regionSelectorOpen = true;
        selector.Closed += (_, _) =>
        {
            _regionSelectorOpen = false;
            ScheduleWarmSurfaces();
        };
        selector.RegionSelected += async (_, selected) =>
        {
            timeline?.Mark("released");
            _lastRegion = selected.Bounds;
            await callback(selected);
        };
        selector.Open(timeline, frozen);
        timeline?.Mark("selector-shown");
    }

    private async Task StartVideoAsync(RecordingOptions options)
    {
        if (options.SourceKind == VideoSourceKind.Region && options.Bounds is null)
        {
            SelectRegion(async selected =>
            {
                // Video records live pixels; the frozen frame is only for screenshots.
                selected.Snapshot?.Dispose();
                await StartVideoAsync(options with { Bounds = selected.Bounds });
            });
            return;
        }
        Interlocked.Increment(ref _activeCaptureOperations);
        _videoStarting = true;
        try
        {
            var rememberedSettings = App.Services.Settings with
            {
                VideoSourceKind = options.SourceKind.ToString().ToLowerInvariant(),
                VideoMicrophoneEnabled = options.IncludeMicrophone,
                VideoMicrophoneName = options.MicrophoneName,
                AudioNoiseSuppression = options.NoiseSuppression,
                AudioAutoLevel = options.AutoLevel,
                VideoCameraEnabled = options.IncludeCamera,
                VideoCameraName = options.CameraName,
                VideoCameraPosition = options.CameraPosition,
                VideoCameraWidth = options.CameraWidth,
                VideoCameraShape = options.CameraShape,
                VideoCameraBackground = options.CameraBackgroundMode,
                VideoCameraBackgroundImage = options.CameraBackgroundImagePath,
                VideoCameraTouchUp = options.CameraTouchUpLevel,
                VideoCameraBrightness = options.CameraBrightness,
                VideoCameraWarmth = options.CameraWarmth,
                VideoCameraContrast = options.CameraContrast,
                VideoFramesPerSecond = options.FramesPerSecond,
                VideoCountdownSeconds = options.CountdownSeconds,
                VideoDrawCursor = options.DrawCursor,
            };
            App.Services.Context.RestoreFocus(_lastSourceWindow);
            RecordingHudWindow.ShowForVideo(
                options,
                async discard =>
                {
                    CaptureRecord? record = null;
                    if (discard) await App.Services.RecordingSession.DiscardAsync();
                    else record = await App.Services.RecordingSession.FinishAsync();
                    if (record is not null) ShowReceipt(record, "Video saved");
                    else ShowError(discard ? "Recording discarded" : "Video was not saved", "No file was created.");
                });
            // The self-view holds the camera for the whole recording and is captured
            // off the screen, so it must be up and placed inside the recorded area
            // before FFmpeg starts writing frames. The preflight has already released
            // its own preview by this point.
            await ShowCameraSelfViewAsync(options);
            await App.Services.RecordingSession.StartVideoAsync(options);
            _ = App.Services.UpdateRecordingDefaultsAsync(rememberedSettings);
        }
        catch (Exception error)
        {
            DismissCameraSelfView();
            ShowError("Video did not start", error.Message);
        }
        finally
        {
            _videoStarting = false;
            Interlocked.Decrement(ref _activeCaptureOperations);
        }
    }

    private async Task ShowCameraSelfViewAsync(RecordingOptions options)
    {
        DismissCameraSelfView();
        _selfView = await CameraSelfViewWindow.ShowForAsync(options, _lastSourceWindow);
    }

    private void DismissCameraSelfView()
    {
        _selfView?.Dismiss();
        _selfView = null;
    }

    /// <summary>
    /// Puts a saved screenshot on the clipboard. Flushed so it outlives CursorPocket:
    /// without that, quitting the app takes the image back off the clipboard. A failure
    /// here is reported in the receipt wording but never fails the capture — the file
    /// is already on disk, which is the part that matters.
    /// </summary>
    private static async Task<bool> CopyImageToClipboardAsync(string path)
    {
        try
        {
            var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(path);
            var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
            package.SetBitmap(Windows.Storage.Streams.RandomAccessStreamReference.CreateFromFile(file));
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
            Windows.ApplicationModel.DataTransfer.Clipboard.Flush();
            return true;
        }
        catch (Exception)
        {
            // Another app can hold the clipboard open, and Flush throws if the
            // clipboard is locked. The screenshot is saved either way.
            return false;
        }
    }

    private void ShowReceipt(CaptureRecord record, string title, string? detail = null)
        => _receipts.Show(new ReceiptRequest(record, title, detail));

    private void ShowError(string title, string detail)
        => _receipts.Show(new ReceiptRequest(null, title, detail, VisualKind: ReceiptVisualKind.Error));

    /// <summary>
    /// The screenshot path's only non-error receipt. A busy clipboard is not a failure
    /// — the file is safe — but the user is about to paste, so it has to be said.
    /// </summary>
    private void ShowClipboardBusy(string title, string detail)
        => _receipts.Show(new ReceiptRequest(null, title, detail, VisualKind: ReceiptVisualKind.Information));

    public async Task<ApplicationUpdateCheckResult> CheckForUpdatesAsync(bool force = true)
    {
        var result = await App.Services.Updates.CheckAsync(force);
        if (force && result.Status == UpdateCheckStatus.UpToDate)
        {
            _receipts.Show(new ReceiptRequest(
                null,
                "CursorPocket is up to date",
                $"Version {App.Services.Updates.CurrentVersion}",
                VisualKind: ReceiptVisualKind.Information));
        }
        else if (force && result.Status is UpdateCheckStatus.Unavailable or UpdateCheckStatus.InvalidManifest)
        {
            ShowError("The update check did not finish", result.Message ?? "GitHub could not be reached. CursorPocket still works offline.");
        }
        return result;
    }

    private void Updates_UpdateAvailable(object? sender, ApplicationUpdateInfo update) =>
        App.DispatcherQueue.TryEnqueue(() => QueueUpdatePrompt(update));

    private void Updates_StateChanged(object? sender, EventArgs eventArgs) =>
        App.DispatcherQueue.TryEnqueue(() => (RootFrame.Content as MainPage)?.RefreshUpdateStatus());

    private void ShowUpdateAvailable(ApplicationUpdateInfo update)
    {
        _pendingUpdate = null;
        _pendingUpdateTimer.Stop();
        _receipts.Show(new ReceiptRequest(
            null,
            $"CursorPocket {update.Version} is ready",
            $"{FormatDownloadSize(update.SizeBytes)} · downloaded only when you approve",
            [
                new ReceiptAction("Download and install", () => DownloadAndInstallUpdateAsync(update)),
                new ReceiptAction("Release notes", () => Windows.System.Launcher.LaunchUriAsync(update.ReleaseNotesUri).AsTask()),
                new ReceiptAction("Later", () => Task.CompletedTask),
            ],
            TimeSpan.FromSeconds(15),
            ReceiptVisualKind.Update));
    }

    private async Task DownloadAndInstallUpdateAsync(ApplicationUpdateInfo update)
    {
        if (IsBusyForUpdate())
        {
            QueueUpdatePrompt(update);
            return;
        }

        try
        {
            _receipts.Show(new ReceiptRequest(
                null,
                $"Downloading CursorPocket {update.Version}",
                "The installer hash is being verified before anything changes.",
                LifetimeOverride: TimeSpan.FromSeconds(6),
                VisualKind: ReceiptVisualKind.Information));
            var downloaded = await App.Services.Updates.DownloadAsync(update);
            App.Services.Updates.LaunchInstaller(downloaded);
            await QuitForUpdateAsync();
        }
        catch (Exception error) when (error is IOException or HttpRequestException or InvalidDataException or InvalidOperationException or Win32Exception)
        {
            ShowError("The update was not installed", error.Message);
        }
    }

    private void QueueUpdatePrompt(ApplicationUpdateInfo update)
    {
        if (_pendingUpdate is null || update.Version > _pendingUpdate.Version)
        {
            _pendingUpdate = update;
        }
        TryShowPendingUpdate();
    }

    private void TryShowPendingUpdate()
    {
        if (_pendingUpdate is not { } update)
        {
            _pendingUpdateTimer.Stop();
            return;
        }
        if (IsBusyForUpdate())
        {
            _pendingUpdateTimer.Start();
            return;
        }
        ShowUpdateAvailable(update);
    }

    private bool IsBusyForUpdate() =>
        App.Services.RecordingSession.IsActive ||
        Volatile.Read(ref _activeEditors) > 0 ||
        Volatile.Read(ref _activeCaptureOperations) > 0 ||
        _regionSelectorOpen ||
        _preflight is not null ||
        RootFrame.Content is OnboardingPage;

    private async Task QuitForUpdateAsync()
    {
        _quitting = true;
        await PersistGeometryAsync();
        _pendingUpdateTimer.Stop();
        _mouseActivity?.Dispose();
        App.Services.Updates.UpdateAvailable -= Updates_UpdateAvailable;
        App.Services.Updates.StateChanged -= Updates_StateChanged;
        if (_subscribedRecording is not null)
        {
            _subscribedRecording.StateChanged -= Recording_StateChanged;
        }
        App.Theme.ThemeChanged -= Theme_ThemeChanged;
        _receipts.Dispose();
        _companion?.Close();
        DisposeTray();
        Close();
        ((App)Microsoft.UI.Xaml.Application.Current).Shutdown();
    }

    private static string FormatDownloadSize(long bytes) => $"{bytes / 1024d / 1024d:0.#} MB";

    private void Recording_StateChanged(object? sender, RecordingState state) => App.DispatcherQueue.TryEnqueue(() =>
    {
        _companion?.SetRecording(state is RecordingState.Starting or RecordingState.Recording or RecordingState.Finalizing);
        if (_tray is not null)
        {
            var presentation = TrayPresentation.For(state);
            _tray.Text = presentation.Tooltip;
            _tray.Icon = presentation.IconFilename == "TrayRecording.ico"
                ? _trayRecordingIcon ?? _trayReadyIcon ?? SystemIcons.Application
                : _trayReadyIcon ?? SystemIcons.Application;
        }
        // Release the camera as soon as the recording is no longer running, so the
        // device is free for the next preflight preview.
        if (state is RecordingState.Finalizing or RecordingState.Idle or RecordingState.Failed)
        {
            DismissCameraSelfView();
        }
    });

    private RecordingOptions BuildRememberedVideoOptions()
    {
        var settings = App.Services.Settings;
        var sourceKind = settings.VideoSourceKind switch
        {
            "region" => VideoSourceKind.Region,
            "window" => VideoSourceKind.Window,
            _ => VideoSourceKind.Display,
        };
        // Repeating a setup still records the screen the user is on now, resolved
        // when command mode opened.
        var display = _displayTarget ?? WindowPlacement.DisplayTargetUnderPointer();
        return new RecordingOptions
        {
            SourceKind = sourceKind,
            Bounds = sourceKind switch
            {
                VideoSourceKind.Region => _lastRegion,
                VideoSourceKind.Display => display.Bounds,
                _ => null,
            },
            DisplayOutputIndex = sourceKind == VideoSourceKind.Display ? display.OutputIndex : null,
            WindowHandle = sourceKind == VideoSourceKind.Window ? _lastSourceWindow : null,
            IncludeMicrophone = settings.VideoMicrophoneEnabled,
            MicrophoneName = settings.VideoMicrophoneName,
            NoiseSuppression = settings.AudioNoiseSuppression,
            AutoLevel = settings.AudioAutoLevel,
            IncludeCamera = settings.VideoCameraEnabled,
            CameraName = settings.VideoCameraName,
            CameraPosition = settings.VideoCameraPosition,
            CameraWidth = settings.VideoCameraWidth,
            CameraShape = settings.VideoCameraShape,
            CameraBackgroundMode = settings.VideoCameraBackground,
            CameraBackgroundImagePath = settings.VideoCameraBackgroundImage,
            CameraTouchUpLevel = settings.VideoCameraTouchUp,
            CameraBrightness = settings.VideoCameraBrightness,
            CameraWarmth = settings.VideoCameraWarmth,
            CameraContrast = settings.VideoCameraContrast,
            FramesPerSecond = settings.VideoFramesPerSecond,
            CountdownSeconds = settings.VideoCountdownSeconds,
            DrawCursor = settings.VideoDrawCursor,
        };
    }

    private void Services_SettingsChanged(object? sender, AppSettings settings) =>
        App.DispatcherQueue.TryEnqueue(() =>
        {
            var shouldRescheduleAutomaticCheck =
                ApplicationUpdateCoordinator.ShouldRescheduleAutomaticCheck(_automaticUpdatesEnabled, settings.AutomaticallyCheckForUpdates);
            _automaticUpdatesEnabled = settings.AutomaticallyCheckForUpdates;
            if (shouldRescheduleAutomaticCheck)
            {
                App.Services.Updates.ScheduleAutomaticCheck();
            }
            App.Theme.SetMode(settings.ThemeMode);
            App.Theme.SetGlassTransparency(settings.GlassTransparency);
            SubscribeToRecordingState();
            _companion?.SetMode(settings.CursorCompanionMode);
            if (_mouseActivity is not null)
            {
                _mouseActivity.GestureEnabled = settings.MouseGestureEnabled;
                _mouseActivity.GestureSensitivity = settings.MouseGestureSensitivity;
            }
            if (_companionTrayItem is not null)
            {
                _companionTrayItem.Text = settings.CursorCompanionMode == "off" ? "Show cursor companion" : "Hide cursor companion";
            }
        });

    private void InitializeCompanion()
    {
        _companion = new NativeCompanionWindow(App.Services.Settings.CursorCompanionMode);
        _companion.OpenRequested += (_, _) => ShowCommandPalette();
        _mouseActivity = new MouseActivityService
        {
            GestureEnabled = App.Services.Settings.MouseGestureEnabled,
            GestureSensitivity = App.Services.Settings.MouseGestureSensitivity,
        };
        // Raised from a timer thread, so it has to marshal like the others.
        _mouseActivity.ChordHold += (_, _) =>
        {
            if (App.Services.Settings.MouseChordEnabled)
            {
                App.DispatcherQueue.TryEnqueue(() => ShowCommandPalette());
            }
        };
        // Moved is a coalesced signal: at most one dispatcher item is in flight and
        // it reads the newest pointer position, rather than queueing one closure per
        // mouse event.
        _mouseActivity.Moved += (_, _) => App.DispatcherQueue.TryEnqueue(FollowPointer);
        _mouseActivity.DoubleCircle += (_, _) => App.DispatcherQueue.TryEnqueue(() => ShowCommandPalette());
        // The hook goes live only now that every handler is attached.
        _mouseActivity.Start();
    }

    private void FollowPointer()
    {
        if (_mouseActivity?.TryConsumeLatestPosition(out var x, out var y) == true)
        {
            _companion?.Follow(x, y);
            RecordingHudWindow.NotifyPointerMoved(x, y);
        }
    }

    private void InitializeTray()
    {
        _trayReadyIcon = LoadTrayIcon("TrayReady.ico");
        _trayRecordingIcon = LoadTrayIcon("TrayRecording.ico");
        _tray = new System.Windows.Forms.NotifyIcon
        {
            Text = "CursorPocket · ready",
            Visible = true,
            Icon = _trayReadyIcon ?? SystemIcons.Application,
        };
        var menu = _trayMenu = new System.Windows.Forms.ContextMenuStrip
        {
            ShowImageMargin = false,
            Padding = new System.Windows.Forms.Padding(6),
            Font = new Font("Segoe UI Variable Text", 10f),
        };
        menu.Items.Add("Open command mode", null, (_, _) => App.DispatcherQueue.TryEnqueue(() => ShowCommandPalette()));
        menu.Items.Add("Screenshot…", null, (_, _) => App.DispatcherQueue.TryEnqueue(() => ShowCommandPalette("screenshot")));
        menu.Items.Add("Video…", null, (_, _) => App.DispatcherQueue.TryEnqueue(ShowVideoPreflight));
        menu.Items.Add("Repeat video", null, (_, _) => App.DispatcherQueue.TryEnqueue(async () => await RepeatVideoRecordingAsync()));
        menu.Items.Add("Audio note", null, (_, _) => App.DispatcherQueue.TryEnqueue(async () => await ToggleAudioRecordingAsync()));
        menu.Items.Add("Highlighted text", null, (_, _) => App.DispatcherQueue.TryEnqueue(async () => await CaptureTextAsync()));
        menu.Items.Add("Current link", null, (_, _) => App.DispatcherQueue.TryEnqueue(async () => await CaptureLinkAsync()));
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        // Two ways into the editor for an image CursorPocket did not take. On the tray
        // rather than in command mode, so neither costs a bare key that would then have to
        // be registered and unregistered around every capture.
        menu.Items.Add("Mark up clipboard image", null, (_, _) => App.DispatcherQueue.TryEnqueue(async () => await AnnotateClipboardAsync()));
        menu.Items.Add("Mark up an image…", null, (_, _) => App.DispatcherQueue.TryEnqueue(async () => await PickImageToAnnotateAsync()));
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add("Library", null, (_, _) => App.DispatcherQueue.TryEnqueue(ShowLibrary));
        menu.Items.Add("Settings", null, (_, _) => App.DispatcherQueue.TryEnqueue(ShowSettings));
        menu.Items.Add("Open capture folder", null, (_, _) => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(App.Services.Settings.CaptureDirectory) { UseShellExecute = true }));
        _companionTrayItem = new System.Windows.Forms.ToolStripMenuItem(App.Services.Settings.CursorCompanionMode == "off" ? "Show cursor companion" : "Hide cursor companion");
        _companionTrayItem.Click += (_, _) => App.DispatcherQueue.TryEnqueue(async () =>
        {
            var hidden = App.Services.Settings.CursorCompanionMode == "off";
            await App.Services.UpdateSettingsAsync(App.Services.Settings with { CursorCompanionMode = hidden ? "while-moving" : "off" });
        });
        menu.Items.Add(_companionTrayItem);
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add("Quit", null, (_, _) => App.DispatcherQueue.TryEnqueue(Quit));
        menu.Opening += (_, _) => ApplyTrayTheme();
        ApplyTrayTheme();
        _tray.ContextMenuStrip = menu;
        _tray.DoubleClick += (_, _) => App.DispatcherQueue.TryEnqueue(ShowLibrary);
    }

    private void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs eventArgs)
    {
        if (_quitting)
        {
            return;
        }
        eventArgs.Cancel = true;
        _ = PersistGeometryAsync();
        AppWindow.Hide();
    }

    private async void Quit()
    {
        if (App.Services.RecordingSession.IsActive)
        {
            AppWindow.Show();
            Activate();
            var dialog = new Microsoft.UI.Xaml.Controls.ContentDialog
            {
                Title = "A recording is still running",
                Content = "Finish the recording before CursorPocket quits, discard it, or keep the app open.",
                PrimaryButtonText = "Finish and quit",
                SecondaryButtonText = "Discard and quit",
                CloseButtonText = "Cancel",
                DefaultButton = Microsoft.UI.Xaml.Controls.ContentDialogButton.Primary,
                XamlRoot = RootFrame.XamlRoot,
            };
            var result = await dialog.ShowAsync();
            if (result == Microsoft.UI.Xaml.Controls.ContentDialogResult.None) return;
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                if (result == Microsoft.UI.Xaml.Controls.ContentDialogResult.Primary)
                {
                    await App.Services.RecordingSession.FinishAsync(timeout.Token);
                }
                else
                {
                    await App.Services.RecordingSession.DiscardAsync(timeout.Token);
                }
            }
            catch (Exception error)
            {
                ShowError("CursorPocket is still recording", error.Message);
                return;
            }
        }
        _quitting = true;
        await PersistGeometryAsync();
        _pendingUpdateTimer.Stop();
        if (_subscribedRecording is not null)
        {
            _subscribedRecording.StateChanged -= Recording_StateChanged;
        }
        _mouseActivity?.Dispose();
        App.Theme.ThemeChanged -= Theme_ThemeChanged;
        App.Services.Updates.UpdateAvailable -= Updates_UpdateAvailable;
        App.Services.Updates.StateChanged -= Updates_StateChanged;
        _receipts.Dispose();
        _companion?.Close();
        DisposeTray();
        Close();
        ((App)Microsoft.UI.Xaml.Application.Current).Shutdown();
    }

    public Task RepeatVideoRecordingAsync() => StartVideoAsync(BuildRememberedVideoOptions());

    private void Theme_ThemeChanged(object? sender, EventArgs eventArgs) => ApplyTrayTheme();

    private void ApplyTrayTheme()
    {
        if (_trayMenu is null) return;
        var palette = App.Theme.Palette;
        _trayMenu.Renderer = App.Theme.CreateMenuRenderer();
        _trayMenu.BackColor = palette.Background;
        _trayMenu.ForeColor = palette.Text;
        foreach (System.Windows.Forms.ToolStripItem item in _trayMenu.Items)
        {
            item.ForeColor = item.Enabled ? palette.Text : palette.Muted;
            item.BackColor = palette.Background;
        }
        _trayMenu.Invalidate();
    }

    private static Icon? LoadTrayIcon(string filename)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", filename);
        return File.Exists(path) ? new Icon(path) : null;
    }

    private void DisposeTray()
    {
        _tray?.Dispose();
        _tray = null;
        _trayReadyIcon?.Dispose();
        _trayReadyIcon = null;
        _trayRecordingIcon?.Dispose();
        _trayRecordingIcon = null;
    }

    private void SubscribeToRecordingState()
    {
        if (ReferenceEquals(_subscribedRecording, App.Services.Recording))
        {
            return;
        }
        if (_subscribedRecording is not null)
        {
            _subscribedRecording.StateChanged -= Recording_StateChanged;
        }
        _subscribedRecording = App.Services.Recording;
        _subscribedRecording.StateChanged += Recording_StateChanged;
    }

    private void RestoreGeometry()
    {
        var parts = App.Services.Settings.LibraryWindowGeometry.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 4 || !int.TryParse(parts[0], out var x) || !int.TryParse(parts[1], out var y) ||
            !int.TryParse(parts[2], out var width) || !int.TryParse(parts[3], out var height) || width < 720 || height < 540)
        {
            return;
        }
        var requested = new RectInt32(x, y, width, height);
        var nearest = DisplayArea.GetFromRect(requested, DisplayAreaFallback.Nearest);
        if (nearest is null)
        {
            return;
        }
        var work = nearest.WorkArea;
        var safeWidth = Math.Min(width, work.Width);
        var safeHeight = Math.Min(height, work.Height);
        var safeX = Math.Clamp(x, work.X - safeWidth + 96, work.X + work.Width - 96);
        var safeY = Math.Clamp(y, work.Y, work.Y + work.Height - 64);
        AppWindow.MoveAndResize(new RectInt32(safeX, safeY, safeWidth, safeHeight));
    }

    private Task PersistGeometryAsync()
    {
        var position = AppWindow.Position;
        var size = AppWindow.Size;
        return App.Services.UpdateLibraryWindowGeometryAsync($"{position.X},{position.Y},{size.Width},{size.Height}");
    }
}
