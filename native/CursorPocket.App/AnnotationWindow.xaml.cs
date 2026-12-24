using System.Runtime.InteropServices.WindowsRuntime;
using CursorPocket.Core.Annotations;
using CursorPocket.Core.Diagnostics;
using CursorPocket.Core.Media;
using CursorPocket.Core.Models;
using CursorPocket_App.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;
using Windows.System;
using Line = Microsoft.UI.Xaml.Shapes.Line;
using Point = Windows.Foundation.Point;
using Polygon = Microsoft.UI.Xaml.Shapes.Polygon;
using Polyline = Microsoft.UI.Xaml.Shapes.Polyline;

// Microsoft.UI.Xaml.Shapes is deliberately not imported wholesale: its Path collides
// with System.IO.Path, which this file also needs. The shapes it does use are aliased.
using ShapePath = Microsoft.UI.Xaml.Shapes.Path;

namespace CursorPocket_App;

public sealed partial class AnnotationWindow : Window
{
    /// <summary>
    /// Chaikin passes over a freehand stroke. Two is enough to read as a drawn line;
    /// more only multiplies points.
    /// </summary>
    private const int SmoothingPasses = 2;

    /// <summary>
    /// Smallest pointer movement, in source pixels, that is worth appending to a live
    /// freehand stroke.
    /// </summary>
    /// <remarks>
    /// Carried over from the performance pass on main. A Polyline re-tessellates its whole
    /// geometry every frame, so appending every pointer sample makes a long stroke get
    /// slower the longer it gets. Decimating at commit time (which this still does, through
    /// AnnotationGeometry.Decimate) does nothing for the drag itself.
    /// </remarks>
    private const double MinimumStrokeStep = 2.5;

    /// <summary>Corner-radius step and ceiling for a box, in source pixels.</summary>
    private const double CornerRadiusStep = 2;

    private const double MaximumCornerRadius = 24;

    // Set by Open, not the constructor: the window is built ahead of time, before
    // there is a capture to show.
    private string _path = string.Empty;
    private AnnotationOrigin _origin;
    private readonly AnnotationHistory _history = new();
    private readonly Dictionary<int, UIElement> _visuals = [];
    private readonly List<Button> _toolButtons = [];
    private readonly List<Button> _swatchButtons = [];
    private IDisposable? _escapeLease;
    private readonly SemaphoreSlim _outputGate = new(1, 1);
    private bool _opened;

    /// <summary>
    /// Completes once a fresh capture's PNG is on disk. The editor opens on the pixels
    /// in memory while the file is still being written, so anything that touches the
    /// file — saving over it above all — waits for this first.
    /// </summary>
    private Task _committed = Task.CompletedTask;

    /// <summary>
    /// How long to wait after a change before rendering it for the clipboard, so a burst
    /// of marks costs one render rather than one each.
    /// </summary>
    private static readonly TimeSpan ClipboardFollowDelay = TimeSpan.FromMilliseconds(200);

    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _followTimer;
    private int _followedRevision;
    private bool _following;
    private bool _stopFollowing;
    private bool _closed;

    /// <summary>
    /// A private copy of the source for clipboard renders, which run in the background
    /// while the user goes on drawing. Redaction and loupe previews read
    /// <see cref="_source"/> on the UI thread, and GDI+ bitmaps are not thread-safe.
    /// </summary>
    private System.Drawing.Bitmap? _followSource;

    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// The source pixels, held for the session. The first version set the Image source
    /// straight from the file path and re-read that same path at save time, then moved a
    /// temporary file over it — reading and overwriting one file. Holding the bitmap
    /// also gives the eyedropper, redaction, and OCR their pixels.
    /// </summary>
    private System.Drawing.Bitmap _source = null!;

    private int _sourceWidth;
    private int _sourceHeight;

    private AnnotationTool _tool = AnnotationTool.Arrow;
    private AnnotationInk _ink = AnnotationPalette.Default;
    private AnnotationSizeStep _size = AnnotationSizeStep.Medium;
    private bool _boxFilled;
    private bool _ellipseFilled;
    private bool _finished;
    private bool _constrainedLayout;

    /// <summary>
    /// Solid first, deliberately. Pixelation and blur both derive their output from the
    /// pixels underneath, so for short text they are only partially destructive.
    /// </summary>
    private RedactStyle _redactStyle = RedactStyle.Solid;

    private FocusMode _focusMode = FocusMode.Dim;
    private FocusShape _focusShape = FocusShape.Rectangle;
    private double _boxCornerRadius;
    private double _loupeMagnification = 2;

    /// <summary>
    /// Null when Windows has no OCR recognizer installed, which disables one button
    /// rather than taking down the editor.
    /// </summary>
    private readonly OcrTextService? _ocr = OcrTextService.TryCreate();

    /// <summary>The eyedropper's last sample, offered as a seventh ink once taken.</summary>
    private AnnotationInk? _customInk;

    private Button? _customSwatch;

    /// <summary>
    /// What to go back to after the eyedropper takes its one sample. Sampling is a
    /// detour, not a mode: nobody wants to press I and then remember what they were
    /// holding.
    /// </summary>
    private AnnotationTool _toolBeforeEyedrop = AnnotationTool.Arrow;

    /// <summary>
    /// The inline text box while a label is being typed, so Escape can drop it instead
    /// of closing the whole editor around it. Null whenever no label is open.
    /// </summary>
    private TextBox? _textEditor;

    /// <summary>Which crop corner is being dragged, if any. Its opposite is the anchor.</summary>
    private (int Dx, int Dy)? _cropCorner;

    // The gesture in flight. Strokes append to their visual as the pointer moves;
    // everything else rebuilds its visual from the mark, so what is on screen mid-drag
    // is exactly what redo would rebuild.
    private bool _dragging;
    private Point _press;
    private Point _current;
    private List<AnnPoint>? _strokePoints;
    private Polyline? _strokeVisual;
    private Point _lastStrokePoint;

    /// <summary>
    /// Builds everything that does not depend on a capture: the XAML, the theme and
    /// backdrop, the swatches, the key sheet, the accelerators, and the OCR recognizer.
    /// That is most of what made the editor slow to appear, so MainWindow builds one
    /// ahead of time and the capture path only has to call <see cref="Open"/>. Each
    /// window is still used for one capture and then closed, so no state from one
    /// screenshot can reach the next.
    /// </summary>
    public AnnotationWindow()
    {
        InitializeComponent();
        App.Theme.Register(this, Root, SurfaceRole.Workspace);
        App.Theme.ThemeChanged += Theme_ThemeChanged;

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AnnotationTitleBar);

        BuildSwatches();
        BuildKeySheet();
        RegisterOemAccelerators();
        CollectToolButtons();

        // Focus has to land on Loaded, not on Activated: Activated fires before the
        // content tree exists, so Focus() there silently returns false and leaves the
        // window with nothing focused — which is what kept every accelerator dead until
        // the user happened to click a toolbar button.
        CanvasHost.Loaded += (_, _) =>
        {
            CanvasHost.Focus(FocusState.Programmatic);
            _ready.TrySetResult();
        };
        Activated += (_, args) =>
        {
            // Leaving the editor is usually on the way to pasting, so do not wait out
            // the delay.
            if (args.WindowActivationState == WindowActivationState.Deactivated)
            {
                _ = RefreshClipboardAsync();
            }

            // XamlRoot does not exist yet on the first activation, and FocusManager
            // throws rather than returning null when handed a null one.
            if (args.WindowActivationState == WindowActivationState.Deactivated
                || Content?.XamlRoot is null)
            {
                return;
            }

            // Reclaim focus on re-activation, but never take it from the inline text
            // editor: alt-tabbing away mid-sentence and back must not lose the caret.
            if (FocusManager.GetFocusedElement(Content.XamlRoot) is null)
            {
                CanvasHost.Focus(FocusState.Programmatic);
            }
        };
        Closed += (_, _) =>
        {
            App.Theme.ThemeChanged -= Theme_ThemeChanged;
            _escapeLease?.Dispose();

            // Closing right after the last mark must not leave it out of the clipboard.
            // The refresh outlives the window, so it takes over the source if it has not
            // made its own copy yet.
            _closed = true;
            _ = RefreshClipboardAsync();
            if (_following && _followSource is null)
            {
                _followSource = _source;
            }
            else
            {
                _source?.Dispose();
            }

            ReleaseFollowSource();
            _ready.TrySetResult();
            if (_opened && !_finished)
            {
                Cancelled?.Invoke(this, EventArgs.Empty);
            }
        };
    }

    /// <summary>The clipboard, as written by this editor and nothing else.</summary>
    internal CaptureClipboard Clipboard { get; } = new();

    /// <summary>
    /// The automatic copy of a fresh shot. Marks can be drawn before it lands, so the
    /// marked-up image waits for it rather than being replaced by it.
    /// </summary>
    internal Task InitialCopy { get; set; } = Task.CompletedTask;

    /// <summary>Raised when marks could not be carried over to the clipboard image.</summary>
    internal event EventHandler? ClipboardFollowFailed;

    /// <summary>Completes once the editor is on screen and takes keys.</summary>
    public Task Ready => _ready.Task;

    /// <summary>
    /// Puts a capture in the window and lays it out for the display under the pointer.
    /// A fresh screenshot arrives as pixels already in memory, with its file still being
    /// written; anything else is read from <paramref name="path"/>.
    /// </summary>
    public void Open(string path, AnnotationOrigin origin, ScreenshotFrame? frame = null, CaptureTimeline? timeline = null)
    {
        _opened = true;
        _path = path;
        _origin = origin;

        var bounds = WindowPlacement.MonitorUnderPointer(true);
        var scale = WindowPlacement.ScaleFor(this);
        var availableWidth = Math.Max(1, bounds.Right - bounds.Left - 40);
        var availableHeight = Math.Max(1, bounds.Bottom - bounds.Top - 40);
        _constrainedLayout = availableWidth / Math.Max(1, scale) < 860
            || availableHeight / Math.Max(1, scale) < 520;
        AppWindow.MoveAndResize(new RectInt32(
            bounds.Left + 20,
            bounds.Top + 20,
            availableWidth,
            availableHeight));
        timeline?.Mark("editor-placed");

        ImageSource displaySource;
        if (frame is null)
        {
            _source = LoadSource(path, out displaySource);
        }
        else
        {
            _source = frame.Pixels;
            _committed = frame.Committed;
            displaySource = DisplaySource(frame);
        }

        _sourceWidth = _source.Width;
        _sourceHeight = _source.Height;
        timeline?.Mark("editor-preview");

        BuildToolRail();
        if (_constrainedLayout) ApplyConstrainedLayout();

        // The stage is sized to the source bitmap, so a canvas coordinate is an image
        // pixel. Nudging, the native-pixel readout, and a faithful export all rest on
        // that identity; the Viewbox above only scales it to fit the window.
        Stage.Width = _sourceWidth;
        Stage.Height = _sourceHeight;
        DrawingSurface.Width = _sourceWidth;
        DrawingSurface.Height = _sourceHeight;
        ScreenshotImage.Source = displaySource;

        SourceNameText.Text = $"{Path.GetFileName(path)} · {_sourceWidth} × {_sourceHeight}";

        ApplyToolState();
        ApplyHistoryState();
        RefreshGeometry();
        timeline?.Mark("editor-laid-out");

        _escapeLease = App.Services.EscapeHotkey.Capture(() => DispatcherQueue.TryEnqueue(HandleEscape));
        timeline?.Mark("editor-escape-lease");
    }

    private void Theme_ThemeChanged(object? sender, EventArgs eventArgs) => DispatcherQueue.TryEnqueue(() =>
    {
        // A window built ahead of time has no capture yet, so there is no geometry to
        // repaint; Open paints everything from the current theme anyway.
        if (!_opened)
        {
            return;
        }

        ApplyToolState();
        RefreshGeometry();
    });

    public event EventHandler? Saved;

    public event EventHandler? Cancelled;

    /// <summary>Raised when the marked-up image should be put on the clipboard as-is.</summary>
    public event EventHandler<string>? CopyRequested;

    /// <summary>
    /// Raised with the path of a finished PNG that should become a capture of its own,
    /// leaving the original alone. Used when the geometry changed.
    /// </summary>
    public event EventHandler<string>? SavedAsNewCapture;

    /// <summary>Raised when the user throws the capture away entirely.</summary>
    public event EventHandler? Discarded;

    /// <summary>
    /// Raised when the capture should be left on screen as a pin. A fourth output
    /// alongside save, copy, and keep-original: it writes nothing and touches nothing.
    /// </summary>
    public event EventHandler<string>? PinExportRequested;

    // ---------------------------------------------------------------- source loading

    /// <summary>
    /// The preview of a fresh capture, straight from the rows already in memory: one
    /// copy into the bitmap's buffer, where the old path encoded a PNG, wrote it, read
    /// it back, and decoded it twice.
    /// </summary>
    private static ImageSource DisplaySource(ScreenshotFrame frame)
    {
        var bitmap = new WriteableBitmap(frame.Pixels.Width, frame.Pixels.Height);
        using (var stream = bitmap.PixelBuffer.AsStream())
        {
            stream.Write(frame.DisplayPixels, 0, frame.DisplayPixels.Length);
        }

        bitmap.Invalidate();
        return bitmap;
    }

    /// <summary>
    /// Reads the file once into memory and hands back both an independent GDI+ bitmap
    /// for export and a WinUI source for the preview. Neither holds the file open, so
    /// saving can move a new file over it.
    /// </summary>
    private static System.Drawing.Bitmap LoadSource(string path, out ImageSource displaySource)
    {
        var bytes = File.ReadAllBytes(path);

        System.Drawing.Bitmap bitmap;
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            using var decoded = System.Drawing.Image.FromStream(stream);
            bitmap = new System.Drawing.Bitmap(decoded);
        }
        catch (Exception error) when (error is ArgumentException or OutOfMemoryException)
        {
            // GDI+ raises a bare OutOfMemoryException for a malformed image, which reads
            // as a resource problem and gets misdiagnosed. Say what actually happened.
            throw new InvalidOperationException($"'{Path.GetFileName(path)}' could not be opened as an image.", error);
        }

        var image = new BitmapImage();
        using (var winrt = new Windows.Storage.Streams.InMemoryRandomAccessStream())
        {
            using (var writer = new Windows.Storage.Streams.DataWriter(winrt))
            {
                writer.WriteBytes(bytes);
                writer.StoreAsync().AsTask().GetAwaiter().GetResult();
                writer.DetachStream();
            }

            winrt.Seek(0);
            image.SetSource(winrt);
        }

        displaySource = image;
        return bitmap;
    }

    // ------------------------------------------------------------------ toolbar state

    private void CollectToolButtons()
    {
        _toolButtons.AddRange([
            SelectTool, ArrowTool, LineTool, PenTool, HighlightTool, BoxTool, EllipseTool,
            TextTool, StepTool, RedactTool, FocusTool, CropTool, CutTool, ReadTextTool,
            EyedropTool,
        ]);

        // Degrade, never fail. OCR is a Windows language pack the user may simply not
        // have, so a missing recognizer disables one button and says why — it does not
        // offer to install anything, because there is no network in this app.
        if (_ocr is null)
        {
            ReadTextTool.IsEnabled = false;
            ToolTipService.SetToolTip(
                ReadTextTool,
                "Read text needs a Windows OCR language pack · Settings → Time & language → Language & region");
        }
    }

    private void BuildSwatches()
    {
        for (var index = 0; index < AnnotationPalette.Inks.Count; index++)
        {
            var ink = AnnotationPalette.Inks[index];
            var key = (index + 1).ToString();
            var button = new Button
            {
                Style = (Style)Application.Current.Resources["PocketSwatchButton"],
                Tag = ink,
            };
            ToolTipService.SetToolTip(button, $"{ink.Name} · Shift+{key}");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, $"{ink.Name} ink");

            var stack = new StackPanel { Spacing = 1 };
            stack.Children.Add(new Microsoft.UI.Xaml.Shapes.Ellipse
            {
                Width = 16,
                Height = 16,
                Margin = new Thickness(0, 3, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Center,
                Fill = new SolidColorBrush(ToWinUi(ink.Colour)),
            });
            stack.Children.Add(new TextBlock
            {
                Text = key,
                FontFamily = new FontFamily("Cascadia Mono"),
                FontSize = 10,
                IsTextScaleFactorEnabled = false,
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = App.Theme.Brush("PocketMuted"),
            });

            button.Content = stack;
            button.Click += Swatch_Click;
            _swatchButtons.Add(button);
            SwatchStrip.Children.Add(button);
        }

        BuildCustomSwatch();
    }

    /// <summary>
    /// The seventh swatch: whatever the eyedropper last sampled. Until something has been
    /// sampled it shows a colour wheel, so the slot reads as "pick a colour" rather than
    /// as an empty hole.
    /// </summary>
    private void BuildCustomSwatch()
    {
        var button = new Button
        {
            Style = (Style)Application.Current.Resources["PocketSwatchButton"],
        };
        ToolTipService.SetToolTip(button, "Sampled colour · Shift+7 · press I to sample");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, "Sampled ink");

        var stack = new StackPanel { Spacing = 1 };
        var disc = new Microsoft.UI.Xaml.Shapes.Ellipse
        {
            Width = 16,
            Height = 16,
            Margin = new Thickness(0, 3, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center,
            Fill = WheelBrush(),
        };
        stack.Children.Add(disc);
        stack.Children.Add(new TextBlock
        {
            Text = "7",
            FontFamily = new FontFamily("Cascadia Mono"),
            FontSize = 10,
            IsTextScaleFactorEnabled = false,
            HorizontalAlignment = HorizontalAlignment.Center,
            Foreground = App.Theme.Brush("PocketMuted"),
        });

        button.Content = stack;
        button.Click += Swatch_Click;
        _customSwatch = button;
        _swatchButtons.Add(button);
        SwatchStrip.Children.Add(button);
    }

    /// <summary>
    /// The colour wheel, generated in Core and handed over as an image. WinUI ships no
    /// conic or sweep gradient brush, and a fan of wedge-shaped Paths bands visibly at
    /// this size.
    /// </summary>
    private static Brush WheelBrush()
    {
        const int size = 32;
        var pixels = ConicWheel.Render(size);
        var bitmap = new WriteableBitmap(size, size);
        using (var stream = bitmap.PixelBuffer.AsStream())
        {
            stream.Write(pixels, 0, pixels.Length);
        }

        return new ImageBrush { ImageSource = bitmap, Stretch = Stretch.Fill };
    }

    private void ApplyToolState()
    {
        var green = App.Theme.Brush("PocketGreen");
        var greenSoft = App.Theme.Brush("PocketGreenSoft");
        var dim = App.Theme.Brush("PocketInkDim");
        var muted = App.Theme.Brush("PocketMuted");
        var clear = (Brush)Application.Current.Resources["PocketTransparent"];

        foreach (var button in _toolButtons)
        {
            var active = button.Tag is string tag
                && Enum.TryParse<AnnotationTool>(tag, out var tool)
                && tool == _tool;

            // Green is legitimate here because the active tool IS the current selection,
            // one of the four things DESIGN.md allows it on. It stays a soft tint plus a
            // hairline; the only solid green on this surface is the Save button.
            button.Background = active ? greenSoft : clear;
            button.BorderBrush = active ? green : clear;
            PaintToolButton(button, active ? green : dim, active ? green : muted);
        }

        foreach (var button in _swatchButtons)
        {
            var active = ReferenceEquals(button, _customSwatch)
                ? _customInk is not null && ReferenceEquals(_ink, _customInk)
                : ReferenceEquals(button.Tag, _ink);
            // Deliberately not green: green already means the active tool here, and two
            // competing selection greens in one toolbar would make neither readable.
            button.BorderBrush = active ? App.Theme.Brush("PocketInk") : clear;
            button.Background = active ? App.Theme.Brush("PocketRaised") : clear;
            if (button.Content is StackPanel { Children: [_, TextBlock numeral] })
            {
                numeral.Foreground = active ? App.Theme.Brush("PocketInk") : muted;
            }
        }

        BoxFillGlyph.Visibility = _boxFilled ? Visibility.Visible : Visibility.Collapsed;
        EllipseFillGlyph.Visibility = _ellipseFilled ? Visibility.Visible : Visibility.Collapsed;

        // Each variant shows its own glyph, so the toolbar states the mode without the
        // user having to read the status strip to find out what D will do.
        RedactSolidGlyph.Visibility = Show(_redactStyle == RedactStyle.Solid);
        RedactPixelateGlyph.Visibility = Show(_redactStyle == RedactStyle.Pixelate);
        RedactBlurGlyph.Visibility = Show(_redactStyle == RedactStyle.Blur);
        FocusDimGlyph.Visibility = Show(_focusMode == FocusMode.Dim);
        FocusLoupeGlyph.Visibility = Show(_focusMode == FocusMode.Loupe);
        BackdropInnerGlyph.Visibility = Show(Geometry.BackdropIndex != 0);
        ToolTipService.SetToolTip(
            BackdropTool,
            $"Backdrop · B · {AnnotationBackdrops.At(Geometry.BackdropIndex).Name}");

        // The digit says which number is about to be placed, not a generic glyph.
        StepNumberText.Text = MarkerNumbering.Next(_history.Visible).ToString();

        foreach (var button in SizeOptions.Children.OfType<Button>())
        {
            var active = button.Tag is string tag
                && Enum.TryParse<AnnotationSizeStep>(tag, out var step)
                && step == _size;
            // The same selection treatment as a swatch, and for the same reason: green
            // already means the active tool on this surface.
            button.BorderBrush = active ? App.Theme.Brush("PocketInk") : clear;
            button.Background = active ? App.Theme.Brush("PocketRaised") : clear;
            PaintToolButton(button, active ? App.Theme.Brush("PocketInk") : dim, active ? App.Theme.Brush("PocketInk") : muted);
        }

        // Size and colour stay on screen for every tool and dim when the tool ignores
        // them. Collapsing them made the rail jump under the pointer on every tool change.
        var properties = AnnotationToolCatalog.Get(_tool).Properties;
        SetGroupEnabled(SizeSection, properties.HasFlag(AnnotationToolProperties.Size));
        SetGroupEnabled(ColourSection, properties.HasFlag(AnnotationToolProperties.Ink));

        StatusToolText.Text = ToSentenceCase(DescribeTool());

        static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private static void SetGroupEnabled(Panel group, bool enabled)
    {
        group.Opacity = enabled ? 1 : 0.38;
        foreach (var button in Descendants(group).OfType<Button>())
        {
            button.IsEnabled = enabled;
        }

        static IEnumerable<UIElement> Descendants(Panel panel)
        {
            foreach (var child in panel.Children)
            {
                yield return child;
                if (child is Panel nested)
                {
                    foreach (var inner in Descendants(nested))
                    {
                        yield return inner;
                    }
                }
            }
        }
    }

    /// <summary>
    /// Recolours a tool button's glyph and engraved key. Reaches the two elements
    /// through the button's own Content rather than the visual tree, so it works before
    /// the template is realized and needs no x:Name per icon.
    /// </summary>
    private static void PaintToolButton(Button button, Brush glyph, Brush key)
    {
        if (button.Content is not Grid grid)
        {
            return;
        }

        foreach (var child in grid.Children)
        {
            switch (child)
            {
                case ShapePath path:
                    ApplyGlyphBrush(path, glyph);
                    break;
                case Grid nested:
                    foreach (var inner in nested.Children.OfType<ShapePath>())
                    {
                        ApplyGlyphBrush(inner, glyph);
                    }
                    break;
                case TextBlock text:
                    text.Foreground = key;
                    break;
            }
        }
    }

    /// <summary>
    /// A filled icon carries its colour in Fill and a stroked one in Stroke. Setting
    /// both would give a filled glyph an outline it was not drawn with.
    /// </summary>
    private static void ApplyGlyphBrush(ShapePath path, Brush brush)
    {
        if (path.Fill is not null)
        {
            path.Fill = brush;
        }
        else
        {
            path.Stroke = brush;
        }
    }

    private string DescribeTool() => _tool switch
    {
        AnnotationTool.Select => "SELECT · nothing to pick yet",
        AnnotationTool.Arrow => "ARROW",
        AnnotationTool.Line => "LINE · shift snaps to 45°",
        AnnotationTool.Pen => "PEN",
        AnnotationTool.Highlight => "HIGHLIGHTER",
        AnnotationTool.Box => _boxFilled ? "BOX · FILLED · R again for hollow" : "BOX · HOLLOW · R again for filled",
        AnnotationTool.Ellipse => _ellipseFilled ? "ELLIPSE · FILLED · E again for hollow" : "ELLIPSE · HOLLOW · E again for filled",
        AnnotationTool.Text => "TEXT · type, then Enter",
        AnnotationTool.Step => $"STEP {MarkerNumbering.Next(_history.Visible)} · click to place",
        AnnotationTool.Redact => _redactStyle switch
        {
            // Solid says "nothing recoverable" outright, because the other two are not.
            RedactStyle.Solid => "REDACT · SOLID · nothing recoverable · D for pixelate",
            RedactStyle.Pixelate => "REDACT · PIXELATE · partly recoverable · D for blur",
            _ => "REDACT · BLUR · partly recoverable · D for solid",
        },
        AnnotationTool.Focus => _focusMode == FocusMode.Dim
            ? "FOCUS · DIM OUTSIDE · F for loupe"
            : $"FOCUS · LOUPE {_loupeMagnification:0.#}× {_focusShape.ToString().ToUpperInvariant()} · F to cycle",
        AnnotationTool.Eyedrop => "EYEDROPPER · click the screenshot to take its colour",
        AnnotationTool.Crop => Geometry.Crop is null
            ? "CROP · drag what to keep"
            : "CROP · drag a corner to adjust · Ctrl+Z undoes",
        AnnotationTool.Cut => "CUT · drag across the rows to remove them",
        AnnotationTool.ReadText => _ocr is null
            ? "READ TEXT · no Windows OCR language pack installed"
            : "READ TEXT · click for the whole shot, drag for a region",
        _ => _tool.ToString().ToUpperInvariant(),
    };

    private void ApplyHistoryState()
    {
        UndoButton.IsEnabled = _history.CanUndo;
        RedoButton.IsEnabled = _history.CanRedo;
        FollowClipboard();
    }

    // ------------------------------------------------------------------- tool changes

    private void Tool_Click(object sender, RoutedEventArgs eventArgs)
    {
        if (sender is Button { Tag: string tag } && Enum.TryParse<AnnotationTool>(tag, out var tool))
        {
            SelectTool_(tool);
        }
    }

    /// <summary>
    /// Arms a tool, or cycles its variant when it is already armed. Pressing the same
    /// key again is how a variant is reached, so the toolbar needs no hover submenu and
    /// the status strip can always say what the next press will do.
    /// </summary>
    private void SelectTool_(AnnotationTool tool)
    {
        if (_tool == tool)
        {
            switch (tool)
            {
                case AnnotationTool.Box:
                    _boxFilled = !_boxFilled;
                    break;
                case AnnotationTool.Ellipse:
                    _ellipseFilled = !_ellipseFilled;
                    break;
                case AnnotationTool.Redact:
                    _redactStyle = _redactStyle switch
                    {
                        RedactStyle.Solid => RedactStyle.Pixelate,
                        RedactStyle.Pixelate => RedactStyle.Blur,
                        _ => RedactStyle.Solid,
                    };
                    break;
                case AnnotationTool.Focus:
                    CycleFocus();
                    break;
            }
        }
        else if (tool == AnnotationTool.Eyedrop)
        {
            // Remember what to come back to before the detour starts.
            _toolBeforeEyedrop = _tool == AnnotationTool.Eyedrop ? AnnotationTool.Arrow : _tool;
        }

        _tool = tool;
        ApplyToolState();
    }

    /// <summary>
    /// Dim, then the loupe in each of its three outlines — the same four-step cycle the
    /// reference tool uses, reached by pressing F again rather than by a submenu.
    /// </summary>
    private void CycleFocus()
    {
        (_focusMode, _focusShape) = (_focusMode, _focusShape) switch
        {
            (FocusMode.Dim, _) => (FocusMode.Loupe, FocusShape.Ellipse),
            (FocusMode.Loupe, FocusShape.Ellipse) => (FocusMode.Loupe, FocusShape.Rectangle),
            (FocusMode.Loupe, FocusShape.Rectangle) => (FocusMode.Loupe, FocusShape.Rounded),
            _ => (FocusMode.Dim, FocusShape.Rectangle),
        };
    }

    private void Swatch_Click(object sender, RoutedEventArgs eventArgs)
    {
        if (sender is Button { Tag: AnnotationInk ink })
        {
            _ink = ink;
            ApplyToolState();
        }
    }

    private void SizeOption_Click(object sender, RoutedEventArgs eventArgs)
    {
        if (sender is Button { Tag: string tag } && Enum.TryParse<AnnotationSizeStep>(tag, out var size))
        {
            SetSize(size);
        }
    }

    private void SetSize(AnnotationSizeStep size)
    {
        _size = size;
        ApplyToolState();
    }

    /// <summary>
    /// Steps the mark size from the bracket keys and the wheel. Neither wraps: a key
    /// that went from largest back to smallest would feel broken.
    /// </summary>
    private void StepSize(int direction) => SetSize(AnnotationMetrics.Step(_size, direction));

    // -------------------------------------------------------------------- drawing

    private double CurrentStrokeWidth => _tool == AnnotationTool.Highlight
        ? AnnotationMetrics.HighlightWidth(_sourceWidth, _sourceHeight, _size)
        : AnnotationMetrics.StrokeWidth(_sourceWidth, _sourceHeight, _size);

    private static DrawModifiers CurrentModifiers()
    {
        var modifiers = DrawModifiers.None;
        if (IsDown(VirtualKey.Shift))
        {
            modifiers |= DrawModifiers.Constrain;
        }

        if (IsDown(VirtualKey.Menu))
        {
            modifiers |= DrawModifiers.CenterOnPress;
        }

        return modifiers;
    }

    private static bool IsDown(VirtualKey key) =>
        Microsoft.UI.Input.InputKeyboardSource
            .GetKeyStateForCurrentThread(key)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    private void DrawingSurface_PointerPressed(object sender, PointerRoutedEventArgs eventArgs)
    {
        _press = eventArgs.GetCurrentPoint(DrawingSurface).Position;
        _current = _press;

        if (_tool == AnnotationTool.Text)
        {
            BeginText(_press);
            return;
        }

        if (_tool == AnnotationTool.Step)
        {
            // A marker is placed, not dragged: one click, one number.
            Commit(new MarkerMark
            {
                Id = _history.AllocateId(),
                Colour = _ink.Colour,
                StrokeWidth = CurrentStrokeWidth,
                Center = ToAnn(_press),
                Number = MarkerNumbering.Next(_history.Visible),
                Radius = MarkerNumbering.RadiusFor(_sourceWidth, _sourceHeight, _size),
            });
            return;
        }

        if (_tool == AnnotationTool.Eyedrop)
        {
            SampleColour(_press);
            return;
        }

        if (_tool == AnnotationTool.Select)
        {
            // Nothing to select yet: marks are not yet individually addressable. The
            // status strip says so rather than the click doing nothing unexplained.
            return;
        }

        // Grabbing a corner adjusts the existing crop; pressing anywhere else replaces it.
        _cropCorner = _tool == AnnotationTool.Crop ? CropCornerAt(_press) : null;

        DrawingSurface.CapturePointer(eventArgs.Pointer);
        _dragging = true;

        if (_tool is AnnotationTool.Pen or AnnotationTool.Highlight)
        {
            _strokePoints = [ToAnn(_press)];
            _lastStrokePoint = _press;
            var highlighting = _tool == AnnotationTool.Highlight;
            _strokeVisual = new Polyline
            {
                // Opaque brush plus element opacity, matching the committed visual: a
                // translucent brush would make the stroke darken itself as it crossed
                // over, and then jump when the commit replaced it with the correct one.
                Stroke = new SolidColorBrush(ToWinUi(StrokeColour().WithAlpha(255))),
                Opacity = highlighting ? AnnotationPalette.HighlightAlpha / 255d : 1,
                StrokeThickness = CurrentStrokeWidth,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
            };
            _strokeVisual.Points.Add(_press);
            DrawingSurface.Children.Add(_strokeVisual);
        }

        UpdateReadout();
    }

    private void DrawingSurface_PointerMoved(object sender, PointerRoutedEventArgs eventArgs)
    {
        _current = eventArgs.GetCurrentPoint(DrawingSurface).Position;
        UpdateReadout();

        if (!_dragging)
        {
            return;
        }

        if (_strokeVisual is not null && _strokePoints is not null)
        {
            // A stroke appends rather than rebuilding: rebuilding a growing polyline on
            // every pointer move would be quadratic over a long stroke. Samples closer
            // than one step are dropped for the same reason — the Polyline re-tessellates
            // everything it holds on every frame, so a long stroke would otherwise get
            // slower the longer it got. The commit-time smoothing pass reads the same
            // point list, so the saved shape is unaffected.
            if (SquaredDistance(_current, _lastStrokePoint) >= MinimumStrokeStep * MinimumStrokeStep)
            {
                _lastStrokePoint = _current;
                _strokePoints.Add(ToAnn(_current));
                _strokeVisual.Points.Add(_current);
            }

            return;
        }

        RebuildPreview();
    }

    private void DrawingSurface_PointerReleased(object sender, PointerRoutedEventArgs eventArgs)
    {
        if (!_dragging)
        {
            return;
        }

        _dragging = false;
        _current = eventArgs.GetCurrentPoint(DrawingSurface).Position;
        DrawingSurface.ReleasePointerCapture(eventArgs.Pointer);
        ClearPreview();

        if (_tool == AnnotationTool.Crop)
        {
            var frame = PendingCrop();
            _cropCorner = null;
            if (frame.Width >= 8 && frame.Height >= 8)
            {
                ApplyGeometry(Geometry with { Crop = frame });
                RefreshGeometry();
                ApplyHistoryState();
            }

            ApplyToolState();
            UpdateReadout();
            return;
        }

        if (_tool == AnnotationTool.Cut)
        {
            var band = PendingCut();
            if (band.Length >= 4)
            {
                ApplyGeometry(Geometry with { Cuts = [.. Geometry.Cuts, band] });
                RefreshGeometry();
                ApplyHistoryState();
            }

            ApplyToolState();
            UpdateReadout();
            return;
        }

        if (_tool == AnnotationTool.ReadText)
        {
            // A drag reads that rectangle; a click, which leaves a rect of nothing, reads
            // the whole shot. Reading commits no mark, so the tool stays armed.
            var region = CurrentRect(CurrentModifiers());
            _ = ReadTextAsync(region.Width > 4 && region.Height > 4 ? region : null);
            UpdateReadout();
            return;
        }

        var mark = BuildMark();
        if (mark is not null)
        {
            Commit(mark);
        }

        _strokePoints = null;
        _strokeVisual = null;
        UpdateReadout();
    }

    private void DrawingSurface_PointerExited(object sender, PointerRoutedEventArgs eventArgs)
    {
        if (!_dragging)
        {
            StatusPointerText.Text = string.Empty;
        }
    }

    /// <summary>
    /// The wheel changes the active tool's size. Holding Alt changes the secondary knob
    /// instead — a box's corner radius, or the loupe's magnification.
    /// </summary>
    private void DrawingSurface_PointerWheelChanged(object sender, PointerRoutedEventArgs eventArgs)
    {
        var delta = eventArgs.GetCurrentPoint(DrawingSurface).Properties.MouseWheelDelta;
        if (delta == 0)
        {
            return;
        }

        eventArgs.Handled = true;
        var direction = Math.Sign(delta);

        if (!IsDown(VirtualKey.Menu))
        {
            StepSize(direction);
            return;
        }

        switch (_tool)
        {
            case AnnotationTool.Box:
                _boxCornerRadius = Math.Clamp(_boxCornerRadius + (direction * CornerRadiusStep), 0, MaximumCornerRadius);
                StatusSizeText.Text = $"radius {_boxCornerRadius:0} px";
                break;
            case AnnotationTool.Focus when _focusMode == FocusMode.Loupe:
                _loupeMagnification = Math.Clamp(_loupeMagnification + (direction * 0.25), 1.25, 6);
                ApplyToolState();
                break;
            default:
                StepSize(direction);
                break;
        }
    }

    /// <summary>
    /// Samples the screenshot's own pixels and offers the result as the seventh ink.
    /// Reads the decoded source, never the screen: sampling the screen would pick up
    /// CursorPocket's own toolbar sitting over the image.
    /// </summary>
    private void SampleColour(Point point)
    {
        var x = Math.Clamp((int)Math.Round(point.X), 0, _sourceWidth - 1);
        var y = Math.Clamp((int)Math.Round(point.Y), 0, _sourceHeight - 1);
        var sampled = _source.GetPixel(x, y);
        var colour = new AnnColor(255, sampled.R, sampled.G, sampled.B);

        _customInk = new AnnotationInk("Sampled", $"#{sampled.R:X2}{sampled.G:X2}{sampled.B:X2}");
        _ink = _customInk;

        if (_customSwatch?.Content is StackPanel { Children: [Microsoft.UI.Xaml.Shapes.Ellipse disc, _] })
        {
            // The wheel was the "nothing sampled yet" state; a flat disc of the actual
            // colour is more informative than a gradient once there is one to show.
            disc.Fill = new SolidColorBrush(ToWinUi(colour));
        }

        // Sampling is a detour, not a mode.
        _tool = _toolBeforeEyedrop;
        ApplyToolState();
        StatusToolText.Text = $"SAMPLED #{sampled.R:X2}{sampled.G:X2}{sampled.B:X2} · now inking with it";
    }

    /// <summary>
    /// Turns the gesture in flight into a mark. Every shape's geometry comes from
    /// AnnotationGeometry, which is also what the exporter uses, so the preview and the
    /// saved file cannot describe different shapes.
    /// </summary>
    private AnnotationMark? BuildMark()
    {
        var id = _history.AllocateId();
        var colour = StrokeColour();
        var width = CurrentStrokeWidth;
        var modifiers = CurrentModifiers();

        switch (_tool)
        {
            case AnnotationTool.Pen:
            case AnnotationTool.Highlight:
            {
                if (_strokePoints is null || _strokePoints.Count < 2)
                {
                    return null;
                }

                var spacing = AnnotationMetrics.StrokeSampleSpacing(_sourceWidth, _sourceHeight);
                var thinned = AnnotationGeometry.Decimate(_strokePoints, spacing);
                var smoothed = AnnotationGeometry.Smooth(thinned, SmoothingPasses);
                return new StrokeMark
                {
                    Id = id,
                    Colour = colour,
                    StrokeWidth = width,
                    Points = smoothed,
                    Highlight = _tool == AnnotationTool.Highlight,
                };
            }

            case AnnotationTool.Arrow:
            {
                var end = EndPoint(modifiers);
                if ((end - ToAnn(_press)).Length < 2)
                {
                    return null;
                }

                return new ArrowMark { Id = id, Colour = colour, StrokeWidth = width, Start = ToAnn(_press), End = end };
            }

            case AnnotationTool.Line:
            {
                var end = EndPoint(modifiers);
                if ((end - ToAnn(_press)).Length < 2)
                {
                    return null;
                }

                return new LineMark { Id = id, Colour = colour, StrokeWidth = width, Start = ToAnn(_press), End = end };
            }

            case AnnotationTool.Box:
            {
                var rect = CurrentRect(modifiers);
                return rect.Width < 2 || rect.Height < 2
                    ? null
                    : new BoxMark
                    {
                        Id = id,
                        Colour = colour,
                        StrokeWidth = width,
                        Rect = rect,
                        Filled = _boxFilled,
                        CornerRadius = _boxCornerRadius,
                    };
            }

            case AnnotationTool.Redact:
            {
                var rect = CurrentRect(modifiers);
                // A redaction narrower than this cannot hold a block and is almost
                // certainly a stray click rather than an intent to obscure something.
                return rect.Width < 4 || rect.Height < 4
                    ? null
                    : new RedactMark
                    {
                        Id = id,
                        Colour = colour,
                        StrokeWidth = width,
                        Rect = rect,
                        Style = _redactStyle,
                    };
            }

            case AnnotationTool.Focus:
            {
                var rect = CurrentRect(modifiers);
                return rect.Width < 8 || rect.Height < 8
                    ? null
                    : new FocusMark
                    {
                        Id = id,
                        Colour = colour,
                        StrokeWidth = width,
                        Rect = rect,
                        Mode = _focusMode,
                        Shape = _focusShape,
                        Magnification = _loupeMagnification,
                    };
            }

            case AnnotationTool.Ellipse:
            {
                var rect = CurrentRect(modifiers);
                return rect.Width < 2 || rect.Height < 2
                    ? null
                    : new EllipseMark { Id = id, Colour = colour, StrokeWidth = width, Rect = rect, Filled = _ellipseFilled };
            }

            default:
                return null;
        }
    }

    private AnnPoint EndPoint(DrawModifiers modifiers) => modifiers.HasFlag(DrawModifiers.Constrain)
        ? AnnotationGeometry.ConstrainToAngle(ToAnn(_press), ToAnn(_current))
        : ToAnn(_current);

    private AnnRect CurrentRect(DrawModifiers modifiers) => AnnotationGeometry.ClampToImage(
        AnnotationGeometry.RectFromDrag(ToAnn(_press), ToAnn(_current), modifiers),
        _sourceWidth,
        _sourceHeight);

    private AnnColor StrokeColour() => _tool == AnnotationTool.Highlight
        ? _ink.Colour.WithAlpha(AnnotationPalette.HighlightAlpha)
        : _ink.Colour;

    private void Commit(AnnotationMark mark)
    {
        // Adding discards whatever was ahead of the index, so any element still drawing
        // an undone mark has to go with it — otherwise a redone-then-replaced mark would
        // linger on screen with nothing in history to account for it.
        _history.Add(mark);
        PruneStaleVisuals();
        AddVisual(mark);
        RefreshDimLayer();
        ApplyHistoryState();

        // The tool stays armed: three arrows in a row is three drags, not three presses
        // of A. The new mark is deliberately not selected, because fresh handles on a
        // just-drawn arrow are noise, and a stray drag is one Ctrl+Z away. The strip is
        // refreshed so it keeps describing the armed tool rather than the last gesture.
        ApplyToolState();
    }

    private void PruneStaleVisuals()
    {
        var live = _history.Visible.Select(mark => mark.Id).ToHashSet();
        foreach (var id in _visuals.Keys.Where(id => !live.Contains(id)).ToList())
        {
            if (_visuals.Remove(id, out var visual))
            {
                DrawingSurface.Children.Remove(visual);
            }
        }
    }

    private void AddVisual(AnnotationMark mark)
    {
        var visual = CreateVisual(mark);
        _visuals[mark.Id] = visual;
        DrawingSurface.Children.Add(visual);
    }

    // ------------------------------------------------------------------ preview shapes

    private UIElement? _preview;
    private bool _previewPunchesDim;

    private void RebuildPreview()
    {
        ClearPreview();

        if (_tool == AnnotationTool.Crop)
        {
            var frame = PendingCrop();
            var outline = new Microsoft.UI.Xaml.Shapes.Rectangle
            {
                Width = frame.Width,
                Height = frame.Height,
                Stroke = App.Theme.Brush("PocketGreen"),
                StrokeThickness = Math.Max(1, CurrentStrokeWidth / 3),
            };
            Canvas.SetLeft(outline, frame.X);
            Canvas.SetTop(outline, frame.Y);
            _preview = outline;
            DrawingSurface.Children.Add(_preview);
            return;
        }

        if (_tool == AnnotationTool.Cut)
        {
            var band = PendingCut();
            var strip = new Microsoft.UI.Xaml.Shapes.Rectangle
            {
                Width = _sourceWidth,
                Height = band.Length,
                Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(AnnotationExport.DimAlpha, 0, 0, 0)),
                Stroke = App.Theme.Brush("PocketBlue"),
                StrokeThickness = Math.Max(1, CurrentStrokeWidth / 3),
                StrokeDashArray = [4, 3],
            };
            Canvas.SetLeft(strip, 0);
            Canvas.SetTop(strip, band.Offset);
            _preview = strip;
            DrawingSurface.Children.Add(_preview);
            return;
        }

        if (_tool == AnnotationTool.ReadText)
        {
            // A dashed marquee rather than a mark: this region is being read, not drawn,
            // and nothing will be committed when the pointer comes up.
            var region = CurrentRect(CurrentModifiers());
            var marquee = new Microsoft.UI.Xaml.Shapes.Rectangle
            {
                Width = region.Width,
                Height = region.Height,
                Stroke = App.Theme.Brush("PocketBlue"),
                StrokeThickness = Math.Max(1, CurrentStrokeWidth / 3),
                StrokeDashArray = [4, 3],
                Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(24, 127, 187, 255)),
            };
            Canvas.SetLeft(marquee, region.X);
            Canvas.SetTop(marquee, region.Y);
            _preview = marquee;
            DrawingSurface.Children.Add(_preview);
            return;
        }

        var mark = BuildMark();
        if (mark is null)
        {
            return;
        }

        // The provisional mark is discarded, so its identity must not be spent.
        _preview = CreateVisual(mark);
        DrawingSurface.Children.Add(_preview);

        if (mark is FocusMark { Mode: FocusMode.Dim } focus)
        {
            _previewPunchesDim = true;
            RefreshDimLayer(focus);
        }
    }

    private void ClearPreview()
    {
        if (_preview is not null)
        {
            DrawingSurface.Children.Remove(_preview);
            _preview = null;
        }

        // A dim region being dragged out punched a provisional hole in the shared layer;
        // close it again, or a cancelled drag would leave a bright patch behind.
        if (_previewPunchesDim)
        {
            _previewPunchesDim = false;
            RefreshDimLayer();
        }
    }

    /// <summary>
    /// The one place a mark becomes a WinUI element. Its geometry comes from the same
    /// Core helpers the exporter uses, so the two cannot disagree about shape.
    /// </summary>
    private UIElement CreateVisual(AnnotationMark mark)
    {
        var brush = new SolidColorBrush(ToWinUi(mark.Colour));
        switch (mark)
        {
            case ArrowMark arrow:
            {
                // A filled polygon, not a stroked line with an arrow cap: cap styles
                // differ per renderer and scale with pen width in renderer-specific
                // ways, which is exactly how the drawn and saved arrows diverged.
                var polygon = new Polygon { Fill = brush };
                foreach (var point in AnnotationGeometry.ArrowOutline(arrow.Start, arrow.End, arrow.StrokeWidth))
                {
                    polygon.Points.Add(ToXaml(point));
                }

                return polygon;
            }

            case LineMark line:
                return new Line
                {
                    X1 = line.Start.X,
                    Y1 = line.Start.Y,
                    X2 = line.End.X,
                    Y2 = line.End.Y,
                    Stroke = brush,
                    StrokeThickness = line.StrokeWidth,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                };

            case StrokeMark stroke:
            {
                // A highlighter strokes opaque and composites once, through the element's
                // own opacity. Stroking a translucent brush directly makes a single
                // stroke darken itself everywhere it crosses over, which a highlighter
                // never does on paper. The exporter does the same thing with a layer
                // bitmap, so the two agree.
                var opaque = stroke.Highlight
                    ? new SolidColorBrush(ToWinUi(stroke.Colour.WithAlpha(255)))
                    : brush;
                var polyline = new Polyline
                {
                    Stroke = opaque,
                    Opacity = stroke.Highlight ? stroke.Colour.A / 255d : 1,
                    StrokeThickness = stroke.StrokeWidth,
                    StrokeLineJoin = PenLineJoin.Round,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                };
                foreach (var point in stroke.Points)
                {
                    polyline.Points.Add(ToXaml(point));
                }

                return polyline;
            }

            case BoxMark box:
            {
                var rectangle = new Microsoft.UI.Xaml.Shapes.Rectangle
                {
                    Width = box.Rect.Width,
                    Height = box.Rect.Height,
                    RadiusX = box.CornerRadius,
                    RadiusY = box.CornerRadius,
                    Stroke = brush,
                    StrokeThickness = box.StrokeWidth,
                    // Filled means filled in the file too. The old surface previewed a
                    // faint fill on every box and exported none of it.
                    Fill = box.Filled
                        ? new SolidColorBrush(ToWinUi(box.Colour.WithAlpha(AnnotationExport.FillAlpha)))
                        : null,
                };
                Canvas.SetLeft(rectangle, box.Rect.X);
                Canvas.SetTop(rectangle, box.Rect.Y);
                return rectangle;
            }

            case EllipseMark ellipse:
            {
                var shape = new Microsoft.UI.Xaml.Shapes.Ellipse
                {
                    Width = ellipse.Rect.Width,
                    Height = ellipse.Rect.Height,
                    Stroke = brush,
                    StrokeThickness = ellipse.StrokeWidth,
                    Fill = ellipse.Filled ? new SolidColorBrush(ToWinUi(ellipse.Colour.WithAlpha(64))) : null,
                };
                Canvas.SetLeft(shape, ellipse.Rect.X);
                Canvas.SetTop(shape, ellipse.Rect.Y);
                return shape;
            }

            case MarkerMark marker:
            {
                // A disc with the number inside it. The digit's colour comes from Core so
                // it matches the exporter's choice: Citron needs dark digits and Violet
                // needs light ones, and two renderers guessing separately disagree.
                var host = new Grid { Width = marker.Radius * 2, Height = marker.Radius * 2 };
                host.Children.Add(new Microsoft.UI.Xaml.Shapes.Ellipse { Fill = brush });
                host.Children.Add(new TextBlock
                {
                    Text = marker.Number.ToString(),
                    FontSize = marker.Radius * (marker.Number > 9 ? 1.05 : 1.3),
                    FontFamily = new FontFamily(AnnotationExport.TextFamily),
                    Foreground = new SolidColorBrush(ToWinUi(AnnotationPalette.OnInk(marker.Colour))),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    IsTextScaleFactorEnabled = false,
                });
                Canvas.SetLeft(host, marker.Center.X - marker.Radius);
                Canvas.SetTop(host, marker.Center.Y - marker.Radius);
                return host;
            }

            case RedactMark redact:
                return PatchImage(AnnotationPatches.Redact(_source, redact), redact.Rect, null, FocusShape.Rectangle);

            case FocusMark { Mode: FocusMode.Loupe } loupe:
                return PatchImage(
                    AnnotationPatches.Loupe(_source, loupe),
                    loupe.Rect,
                    new SolidColorBrush(ToWinUi(loupe.Colour)),
                    loupe.Shape,
                    loupe.StrokeWidth);

            case FocusMark:
                // An empty host holding this mark's place in the z-order. Dim focus
                // regions share one layer, which RefreshDimLayer puts into the host of
                // whichever region owns it.
                return new Canvas { IsHitTestVisible = false };

            case TextMark text:
                return TextVisual(text, brush);

            default:
                throw new NotSupportedException($"No visual for {mark.GetType().Name}.");
        }
    }

    /// <summary>
    /// Shows a pixel patch on the canvas, optionally clipped to a shape and ringed. The
    /// patch itself comes from <see cref="AnnotationPatches"/>, which the exporter also
    /// calls, so the pixels on screen are the pixels in the file.
    /// </summary>
    private UIElement PatchImage(
        AnnotationPatches.Patch patch,
        AnnRect rect,
        Brush? ring,
        FocusShape shape,
        double ringWidth = 0)
    {
        var host = new Grid { Width = rect.Width, Height = rect.Height };

        if (!patch.IsEmpty)
        {
            var bitmap = new WriteableBitmap(patch.Width, patch.Height);
            using (var stream = bitmap.PixelBuffer.AsStream())
            {
                stream.Write(patch.Pixels, 0, patch.Pixels.Length);
            }

            // The patch is painted as a shape's fill rather than shown as an Image with a
            // clip, because UIElement.Clip only accepts a RectangleGeometry — it cannot
            // cut an ellipse. Filling the shape handles all three outlines the same way.
            var canvasShape = ShapeFor(rect, shape);
            canvasShape.Fill = new ImageBrush { ImageSource = bitmap, Stretch = Stretch.Fill };
            host.Children.Add(canvasShape);
        }

        if (ring is not null)
        {
            var outline = ShapeFor(rect, shape);
            outline.Stroke = ring;
            outline.StrokeThickness = ringWidth;
            host.Children.Add(outline);
        }

        Canvas.SetLeft(host, rect.X);
        Canvas.SetTop(host, rect.Y);
        return host;
    }

    /// <summary>
    /// An unpainted shape the size of a focus region. The rounded radius comes from the
    /// exporter's own helper, so a rounded region on screen is the same curve as the one
    /// in the file.
    /// </summary>
    private static Microsoft.UI.Xaml.Shapes.Shape ShapeFor(AnnRect rect, FocusShape shape)
    {
        if (shape == FocusShape.Ellipse)
        {
            return new Microsoft.UI.Xaml.Shapes.Ellipse { Width = rect.Width, Height = rect.Height };
        }

        var radius = shape == FocusShape.Rounded
            ? AnnotationExport.CornerRadiusFor(rect.Width, rect.Height)
            : 0;
        return new Microsoft.UI.Xaml.Shapes.Rectangle
        {
            Width = rect.Width,
            Height = rect.Height,
            RadiusX = radius,
            RadiusY = radius,
        };
    }

    /// <summary>
    /// Rebuilds the one dim layer every dim focus region shares, in the host of the region
    /// that owns it (<see cref="FocusDimming"/>). A provisional region being dragged out
    /// joins the set, so its hole opens live in the existing dim instead of stacking a
    /// second dim over it.
    /// </summary>
    private void RefreshDimLayer(FocusMark? provisional = null)
    {
        var marks = _history.Visible.AsEnumerable();
        if (provisional is not null)
        {
            marks = marks.Append(provisional);
        }

        var regions = FocusDimming.Regions(marks);
        foreach (var mark in _history.Visible.OfType<FocusMark>())
        {
            if (_visuals.TryGetValue(mark.Id, out var visual) && visual is Canvas host)
            {
                host.Children.Clear();
            }
        }

        if (regions.Count == 0)
        {
            return;
        }

        var owner = ReferenceEquals(regions[0], provisional)
            ? _preview as Canvas
            : _visuals.GetValueOrDefault(regions[0].Id) as Canvas;
        owner?.Children.Add(DimOutside(regions));
    }

    /// <summary>
    /// Darkens everything outside the regions, by filling the whole image with one
    /// geometry group whose even-odd rule punches each region out. This mirrors the
    /// exporter's GraphicsPath with FillMode.Alternate exactly; four surrounding bands
    /// would leave the corners of an elliptical or rounded region undimmed.
    /// </summary>
    private UIElement DimOutside(IReadOnlyList<FocusMark> regions)
    {
        var group = new GeometryGroup { FillRule = FillRule.EvenOdd };
        group.Children.Add(new RectangleGeometry
        {
            Rect = new Windows.Foundation.Rect(0, 0, _sourceWidth, _sourceHeight),
        });
        foreach (var region in regions)
        {
            group.Children.Add(HoleGeometry(region));
        }

        return new ShapePath
        {
            Data = group,
            Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(AnnotationExport.DimAlpha, 0, 0, 0)),
            IsHitTestVisible = false,
        };
    }

    private static Geometry HoleGeometry(FocusMark focus)
    {
        var rect = new Windows.Foundation.Rect(focus.Rect.X, focus.Rect.Y, focus.Rect.Width, focus.Rect.Height);
        switch (focus.Shape)
        {
            case FocusShape.Ellipse:
                return new EllipseGeometry
                {
                    Center = new Point(focus.Rect.Center.X, focus.Rect.Center.Y),
                    RadiusX = focus.Rect.Width / 2,
                    RadiusY = focus.Rect.Height / 2,
                };

            case FocusShape.Rounded:
                return RoundedGeometry(rect, AnnotationExport.CornerRadiusFor(rect.Width, rect.Height));

            default:
                return new RectangleGeometry { Rect = rect };
        }
    }

    /// <summary>
    /// A rounded rectangle as a Geometry. WinUI has no rounded RectangleGeometry, and the
    /// abbreviated path syntax cannot be used here either — it only parses through
    /// Path.Data's type converter — so the figure is assembled by hand.
    /// </summary>
    private static PathGeometry RoundedGeometry(Windows.Foundation.Rect rect, double radius)
    {
        var r = Math.Min(radius, Math.Min(rect.Width, rect.Height) / 2);
        var figure = new PathFigure
        {
            StartPoint = new Point(rect.Left + r, rect.Top),
            IsClosed = true,
            IsFilled = true,
        };

        var size = new Windows.Foundation.Size(r, r);
        figure.Segments.Add(new LineSegment { Point = new Point(rect.Right - r, rect.Top) });
        figure.Segments.Add(Arc(new Point(rect.Right, rect.Top + r), size));
        figure.Segments.Add(new LineSegment { Point = new Point(rect.Right, rect.Bottom - r) });
        figure.Segments.Add(Arc(new Point(rect.Right - r, rect.Bottom), size));
        figure.Segments.Add(new LineSegment { Point = new Point(rect.Left + r, rect.Bottom) });
        figure.Segments.Add(Arc(new Point(rect.Left, rect.Bottom - r), size));
        figure.Segments.Add(new LineSegment { Point = new Point(rect.Left, rect.Top + r) });
        figure.Segments.Add(Arc(new Point(rect.Left + r, rect.Top), size));

        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        return geometry;

        static ArcSegment Arc(Point point, Windows.Foundation.Size size) => new()
        {
            Point = point,
            Size = size,
            SweepDirection = SweepDirection.Clockwise,
        };
    }

    /// <summary>
    /// Annotation text, with or without its readability pill. The pill is sized from the
    /// exporter's own measurer rather than from WinUI's, so the pill on screen is the
    /// same rectangle as the pill in the file — two text stacks measure differently, and
    /// letting each size its own pill is how they drift.
    /// </summary>
    private static UIElement TextVisual(TextMark text, Brush brush)
    {
        var measured = AnnotationExport.MeasureText(text.Text, text.FontSize);
        var pad = text.FontSize * AnnotationExport.PillPaddingFactor;

        var label = new TextBlock
        {
            Text = text.Text,
            FontSize = text.FontSize,
            FontFamily = new FontFamily(AnnotationExport.TextFamily),
            IsTextScaleFactorEnabled = false,
        };

        if (!text.Pill)
        {
            label.Foreground = brush;
            label.Margin = new Thickness(pad, pad / 2, 0, 0);
            var bare = new Grid();
            bare.Children.Add(label);
            Canvas.SetLeft(bare, text.Anchor.X);
            Canvas.SetTop(bare, text.Anchor.Y);
            return bare;
        }

        label.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 11, 16, 15));
        var pill = new Border
        {
            Width = measured.Width + (pad * 2),
            Height = measured.Height + pad,
            Padding = new Thickness(pad, pad / 2, pad, pad / 2),
            CornerRadius = new CornerRadius(
                AnnotationExport.CornerRadiusFor(measured.Width + (pad * 2), measured.Height + pad)),
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(240, 242, 247, 244)),
            Child = label,
        };
        Canvas.SetLeft(pill, text.Anchor.X);
        Canvas.SetTop(pill, text.Anchor.Y);
        return pill;
    }

    // ----------------------------------------------------------------- image geometry

    /// <summary>The crop, cuts, and backdrop currently in effect.</summary>
    private DocumentGeometry Geometry => _history.Geometry;

    /// <summary>
    /// The transform from screenshot pixels to exported pixels. Rebuilt on demand rather
    /// than cached, because it is derived entirely from the history and a stale copy would
    /// be worse than a cheap rebuild.
    /// </summary>
    private DocumentTransform BuildTransform()
    {
        var geometry = Geometry;
        var crop = geometry.Crop;
        var content = crop ?? new AnnRect(0, 0, _sourceWidth, _sourceHeight);
        // Backdrop padding scales off the cropped image, not the original: a preset should
        // look the same whether the shot was cropped first or not.
        var backdrop = AnnotationBackdrops.Resolve(
            geometry.BackdropIndex,
            (int)Math.Round(content.Width),
            (int)Math.Round(content.Height));
        return DocumentTransform.Build(_sourceWidth, _sourceHeight, crop, geometry.Cuts, backdrop);
    }

    private void ApplyGeometry(DocumentGeometry geometry) =>
        _history.Add(new GeometryStep(geometry));

    /// <summary>
    /// The crop the current drag describes. Dragging a corner moves that corner and holds
    /// its opposite; dragging anywhere else draws a fresh rectangle.
    /// </summary>
    private AnnRect PendingCrop()
    {
        if (_cropCorner is { } corner && Geometry.Crop is { } existing)
        {
            var anchorX = corner.Dx < 0 ? existing.Right : existing.X;
            var anchorY = corner.Dy < 0 ? existing.Bottom : existing.Y;
            return AnnotationGeometry.ClampToImage(
                AnnRect.FromCorners(new AnnPoint(anchorX, anchorY), ToAnn(_current)),
                _sourceWidth,
                _sourceHeight);
        }

        return CurrentRect(CurrentModifiers());
    }

    /// <summary>The strip the current drag would remove, as whole source rows.</summary>
    private CutBand PendingCut()
    {
        var top = Math.Clamp(Math.Min(_press.Y, _current.Y), 0, _sourceHeight);
        var bottom = Math.Clamp(Math.Max(_press.Y, _current.Y), 0, _sourceHeight);
        return new CutBand(top, Math.Max(0, bottom - top));
    }

    private void Backdrop_Click(object sender, RoutedEventArgs eventArgs) => CycleBackdrop();

    private void BackdropAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs eventArgs)
    {
        if (!ToolKeysActive())
        {
            return;
        }

        eventArgs.Handled = true;
        CycleBackdrop();
    }

    private void CycleBackdrop()
    {
        var geometry = Geometry;
        ApplyGeometry(geometry with { BackdropIndex = AnnotationBackdrops.Next(geometry.BackdropIndex) });
        RefreshGeometry();
        ApplyHistoryState();
    }

    /// <summary>
    /// Redraws everything that depends on the geometry: the backdrop frame, the crop mask
    /// and its handles, the cut seams, and the size readout.
    /// </summary>
    private void RefreshGeometry()
    {
        var transform = BuildTransform();
        var geometry = Geometry;

        // The backdrop is previewed by framing the stage, so the preview is the shape.
        var backdrop = transform.Backdrop;
        if (backdrop.IsEnabled)
        {
            BackdropFrame.Padding = new Thickness(backdrop.Padding);
            BackdropFrame.Background = new SolidColorBrush(ToWinUi(backdrop.Fill));
        }
        else
        {
            BackdropFrame.Padding = new Thickness(0);
            BackdropFrame.Background = null;
        }

        GeometryOverlay.Children.Clear();
        var dim = new SolidColorBrush(Windows.UI.Color.FromArgb(AnnotationExport.DimAlpha, 0, 0, 0));
        var green = App.Theme.Brush("PocketGreen");

        if (geometry.Crop is { } crop)
        {
            // Everything outside the crop is dimmed rather than hidden, so the user can
            // still see what they are giving up and drag a corner back out to reclaim it.
            AddBand(0, 0, _sourceWidth, crop.Y);
            AddBand(0, crop.Bottom, _sourceWidth, _sourceHeight - crop.Bottom);
            AddBand(0, crop.Y, crop.X, crop.Height);
            AddBand(crop.Right, crop.Y, _sourceWidth - crop.Right, crop.Height);

            // Corner brackets rather than filled squares: the same green as the active
            // tool, told apart by form, which is the rule the app already uses for
            // capture kinds.
            var arm = Math.Max(12, Math.Min(crop.Width, crop.Height) * 0.08);
            var weight = Math.Max(2, arm / 6);
            AddBracket(crop.X, crop.Y, arm, weight, 1, 1);
            AddBracket(crop.Right, crop.Y, arm, weight, -1, 1);
            AddBracket(crop.X, crop.Bottom, arm, weight, 1, -1);
            AddBracket(crop.Right, crop.Bottom, arm, weight, -1, -1);
        }

        foreach (var band in geometry.Cuts)
        {
            var strip = new Microsoft.UI.Xaml.Shapes.Rectangle
            {
                Width = _sourceWidth,
                Height = band.Length,
                Fill = dim,
                Stroke = App.Theme.Brush("PocketBlue"),
                StrokeThickness = Math.Max(1, _sourceHeight * 0.002),
                StrokeDashArray = [4, 3],
            };
            Canvas.SetLeft(strip, 0);
            Canvas.SetTop(strip, band.Offset);
            GeometryOverlay.Children.Add(strip);
        }

        UpdateOutputReadout(transform);
        return;

        void AddBand(double x, double y, double width, double height)
        {
            if (width <= 0 || height <= 0)
            {
                return;
            }

            var band = new Microsoft.UI.Xaml.Shapes.Rectangle { Width = width, Height = height, Fill = dim };
            Canvas.SetLeft(band, x);
            Canvas.SetTop(band, y);
            GeometryOverlay.Children.Add(band);
        }

        void AddBracket(double x, double y, double arm, double weight, int dx, int dy)
        {
            Add(x - (dx < 0 ? arm : 0), y - (dy < 0 ? weight : 0), arm, weight);
            Add(x - (dx < 0 ? weight : 0), y - (dy < 0 ? arm : 0), weight, arm);

            void Add(double bx, double by, double bw, double bh)
            {
                var bar = new Microsoft.UI.Xaml.Shapes.Rectangle { Width = bw, Height = bh, Fill = green };
                Canvas.SetLeft(bar, bx);
                Canvas.SetTop(bar, by);
                GeometryOverlay.Children.Add(bar);
            }
        }
    }

    /// <summary>
    /// States the size the export will actually be, which is the whole reason the readout
    /// claims native pixels.
    /// </summary>
    private void UpdateOutputReadout(DocumentTransform transform)
    {
        StatusOutputText.Text = transform.IsIdentity
            ? $"{_sourceWidth} × {_sourceHeight}"
            : $"→ {transform.OutputWidth} × {transform.OutputHeight}";
    }

    /// <summary>
    /// The corner of the crop nearest a point, if the point is close enough to grab it.
    /// Dragging a corner adjusts the crop instead of replacing it.
    /// </summary>
    private (int Dx, int Dy)? CropCornerAt(Point point)
    {
        if (Geometry.Crop is not { } crop)
        {
            return null;
        }

        var tolerance = Math.Max(12, Math.Min(_sourceWidth, _sourceHeight) * 0.03);
        foreach (var (x, y, dx, dy) in new[]
                 {
                     (crop.X, crop.Y, -1, -1),
                     (crop.Right, crop.Y, 1, -1),
                     (crop.X, crop.Bottom, -1, 1),
                     (crop.Right, crop.Bottom, 1, 1),
                 })
        {
            if (Math.Abs(point.X - x) <= tolerance && Math.Abs(point.Y - y) <= tolerance)
            {
                return (dx, dy);
            }
        }

        return null;
    }

    // ---------------------------------------------------------------------------- OCR

    /// <summary>
    /// Reads text out of the screenshot. A click reads the whole image, a drag reads that
    /// rectangle — one key, both behaviours, discoverable by trying.
    /// </summary>
    private async Task ReadTextAsync(AnnRect? region)
    {
        if (_ocr is null)
        {
            return;
        }

        var rect = region is { } area && area.Width > 4 && area.Height > 4
            ? AnnotationPatches.Snap(area, _sourceWidth, _sourceHeight)
            : new System.Drawing.Rectangle(0, 0, _sourceWidth, _sourceHeight);

        StatusToolText.Text = "READING…";
        OcrReading? reading;
        try
        {
            reading = await _ocr.ReadAsync(_source, rect);
        }
        catch (Exception)
        {
            // Degrade, never fail: a recognition error costs the reading, never the shot.
            StatusToolText.Text = "READ TEXT · that region could not be read";
            return;
        }

        if (reading is null)
        {
            StatusToolText.Text = "READ TEXT · that region is too small or too large to read";
            return;
        }

        ShowOcr(reading);
    }

    private void ShowOcr(OcrReading reading)
    {
        OcrText.Text = reading.Text;
        OcrSummaryText.Text = reading.WordCount == 0
            ? $"no text found · {reading.Language}"
            : $"{reading.WordCount} words · {reading.Language}";
        OcrPanel.Visibility = Visibility.Visible;

        // Faint boxes over each word, so it is obvious which part of the image the text
        // came from. Informational blue is reserved for text and link captures, and this
        // is a text capture.
        OcrOverlay.Children.Clear();
        var stroke = App.Theme.Brush("PocketBlue");
        foreach (var word in reading.Words)
        {
            var box = new Microsoft.UI.Xaml.Shapes.Rectangle
            {
                Width = word.Bounds.Width,
                Height = word.Bounds.Height,
                Stroke = stroke,
                StrokeThickness = 1,
                Opacity = 0.4,
            };
            Canvas.SetLeft(box, word.Bounds.X);
            Canvas.SetTop(box, word.Bounds.Y);
            OcrOverlay.Children.Add(box);
        }

        StatusToolText.Text = reading.WordCount == 0
            ? "READ TEXT · nothing recognised here"
            : $"READ TEXT · {reading.WordCount} words · Ctrl+Shift+C copies";
    }

    private void CloseOcr_Click(object sender, RoutedEventArgs eventArgs) => HideOcr();

    private void HideOcr()
    {
        OcrPanel.Visibility = Visibility.Collapsed;
        OcrOverlay.Children.Clear();
        OcrText.Text = string.Empty;
    }

    private void CopyOcrText_Click(object sender, RoutedEventArgs eventArgs) => CopyOcrText();

    /// <summary>
    /// Puts the recognised text on the clipboard, only ever when asked. A screenshot is
    /// on the clipboard from the moment it is taken; silently replacing that with text
    /// would break a promise the app makes everywhere else.
    /// </summary>
    private void CopyOcrText()
    {
        if (string.IsNullOrEmpty(OcrText.Text))
        {
            return;
        }

        var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
        package.SetText(OcrText.Text);
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
        StatusToolText.Text = "TEXT COPIED · the screenshot is no longer on the clipboard";
    }

    private async void SaveOcrText_Click(object sender, RoutedEventArgs eventArgs)
    {
        if (string.IsNullOrWhiteSpace(OcrText.Text))
        {
            return;
        }

        try
        {
            // A normal text capture, so it gets a receipt and a Library row like any
            // other. OCR is the same capture kind reached a different way.
            await App.Services.CaptureStore.SaveTextAsync(OcrText.Text);
            StatusToolText.Text = "SAVED · the recognised text is now its own capture";
        }
        catch (Exception error)
        {
            StatusToolText.Text = $"NOT SAVED · {error.Message}";
        }
    }

    // ---------------------------------------------------------------------- text tool

    private Action? _finishText;

    /// <summary>
    /// Commits the label being typed, if there is one. The Text tool stays armed, so a
    /// click elsewhere starts the next label, and that has to close the open editor
    /// rather than leave it stranded on the canvas.
    /// </summary>
    private bool FinishText()
    {
        if (_finishText is null)
        {
            return false;
        }

        _finishText();
        return true;
    }

    private void BeginText(Point point)
    {
        FinishText();
        var fontSize = AnnotationMetrics.TextSize(_sourceWidth, _sourceHeight, _size);
        var editor = new TextBox
        {
            MinWidth = Math.Max(240, fontSize * 8),
            FontSize = fontSize,
            FontFamily = new FontFamily(AnnotationExport.TextFamily),
            Foreground = new SolidColorBrush(ToWinUi(_ink.Colour)),
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(210, 8, 14, 12)),
            PlaceholderText = "Type, then press Enter",
        };
        Canvas.SetLeft(editor, point.X);
        Canvas.SetTop(editor, point.Y);
        DrawingSurface.Children.Add(editor);
        _textEditor = editor;
        _finishText = Finish;
        editor.Focus(FocusState.Programmatic);

        editor.KeyDown += (_, args) =>
        {
            if (args.Key != VirtualKey.Enter)
            {
                return;
            }

            args.Handled = true;
            Finish();
        };

        void Finish()
        {
            if (!ReferenceEquals(_textEditor, editor))
            {
                return;
            }

            _textEditor = null;
            _finishText = null;
            var value = editor.Text.Trim();
            DrawingSurface.Children.Remove(editor);
            if (value.Length > 0)
            {
                Commit(new TextMark
                {
                    Id = _history.AllocateId(),
                    Colour = _ink.Colour,
                    StrokeWidth = CurrentStrokeWidth,
                    Anchor = ToAnn(point),
                    Text = value,
                    FontSize = fontSize,
                });
            }

            CanvasHost.Focus(FocusState.Programmatic);
        }
    }

    // ------------------------------------------------------------------------ readout

    /// <summary>
    /// The ruler. Idle it reports where the pointer is; mid-drag it reports the size of
    /// the mark in the pixels the export will actually contain.
    /// </summary>
    private void UpdateReadout()
    {
        StatusPointerText.Text = $"x {(int)Math.Round(_current.X)}  y {(int)Math.Round(_current.Y)}";

        if (!_dragging)
        {
            StatusSizeText.Text = string.Empty;
            return;
        }

        if (_tool is AnnotationTool.Arrow or AnnotationTool.Line)
        {
            var end = EndPoint(CurrentModifiers());
            StatusSizeText.Text = $"{(int)Math.Round((end - ToAnn(_press)).Length)} px";
            return;
        }

        if (_tool is AnnotationTool.Pen or AnnotationTool.Highlight)
        {
            StatusSizeText.Text = string.Empty;
            return;
        }

        var rect = CurrentRect(CurrentModifiers());
        StatusSizeText.Text = $"{(int)Math.Round(rect.Width)} × {(int)Math.Round(rect.Height)}";
    }

    // ------------------------------------------------------------------- history keys

    private void Undo_Click(object sender, RoutedEventArgs eventArgs) => Undo();

    private void Redo_Click(object sender, RoutedEventArgs eventArgs) => Redo();

    private void Undo()
    {
        switch (_history.Undo())
        {
            case null:
                return;

            case MarkStep mark:
                if (_visuals.Remove(mark.Mark.Id, out var visual))
                {
                    DrawingSurface.Children.Remove(visual);
                }

                RefreshDimLayer();
                break;

            case GeometryStep:
                // Nothing to unwind by hand: the geometry is read back off the history, so
                // stepping the index back is the undo.
                RefreshGeometry();
                break;
        }

        ApplyHistoryState();
        ApplyToolState();
    }

    private void Redo()
    {
        switch (_history.Redo())
        {
            case null:
                return;

            case MarkStep mark:
                // Rebuilt from the mark, which is only possible because a mark is data
                // rather than a live element. The old surface could not offer redo for
                // exactly that reason.
                AddVisual(mark.Mark);
                RefreshDimLayer();
                break;

            case GeometryStep:
                RefreshGeometry();
                break;
        }

        ApplyHistoryState();
        ApplyToolState();
    }

    // ----------------------------------------------------------------------- key sheet

    private void KeySheet_Click(object sender, RoutedEventArgs eventArgs) => ToggleKeySheet();

    private void ToggleKeySheet() =>
        KeySheet.Visibility = KeySheet.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>
    /// Only the modifiers go here. Every tool key is already engraved on its own button,
    /// so nothing behind this panel is needed for a first successful edit.
    /// </summary>
    private void BuildKeySheet()
    {
        (string Key, string Meaning)[] left =
        [
            ("Shift", "square, circle, or 45° line"),
            ("Alt", "centre the shape on the press point"),
            ("Wheel", "smaller or larger marks"),
            ("Alt+Wheel", "box corner radius · loupe zoom"),
            ("[  ]", "smaller or larger marks"),
        ];
        (string Key, string Meaning)[] right =
        [
            ("1 · 2 · 3", "small, medium, large marks"),
            ("Shift+1 – 6", "ink colour · Shift+7 is the sampled one"),
            ("Ctrl+Z", "undo · Ctrl+Y redoes"),
            ("Ctrl+C", "copy without saving"),
            ("Enter", "save · Esc keeps the original"),
            ("F1", "hide this"),
        ];

        foreach (var (column, rows) in new[] { (KeySheetColumnOne, left), (KeySheetColumnTwo, right) })
        {
            foreach (var (key, meaning) in rows)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
                row.Children.Add(new Border
                {
                    Style = (Style)Application.Current.Resources["PocketKeycap"],
                    Child = new TextBlock
                    {
                        Text = key,
                        VerticalAlignment = VerticalAlignment.Center,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Style = (Style)Application.Current.Resources["PocketNumericText"],
                    },
                });
                row.Children.Add(new TextBlock
                {
                    Text = meaning,
                    VerticalAlignment = VerticalAlignment.Center,
                    Style = (Style)Application.Current.Resources["PocketBodyText"],
                });
                column.Children.Add(row);
            }
        }
    }

    /// <summary>
    /// Bracket keys have no name in the VirtualKey enum, so their accelerators cannot be
    /// written in XAML and are registered here from their OEM scan codes.
    /// </summary>
    private void RegisterOemAccelerators()
    {
        const int oemOpenBracket = 219;
        const int oemCloseBracket = 221;
        const int oemQuestion = 191;

        Add((VirtualKey)oemOpenBracket, VirtualKeyModifiers.None, () => StepSize(-1));
        Add((VirtualKey)oemCloseBracket, VirtualKeyModifiers.None, () => StepSize(1));
        Add((VirtualKey)oemQuestion, VirtualKeyModifiers.Shift, ToggleKeySheet);

        void Add(VirtualKey key, VirtualKeyModifiers modifiers, Action action)
        {
            var accelerator = new KeyboardAccelerator { Key = key, Modifiers = modifiers };
            accelerator.Invoked += (_, args) =>
            {
                if (!ToolKeysActive())
                {
                    return;
                }

                args.Handled = true;
                action();
            };
            Root.KeyboardAccelerators.Add(accelerator);
        }
    }

    // --------------------------------------------------------------------- accelerators

    /// <summary>
    /// One guard for every accelerator on this surface. Bare letters would otherwise
    /// swallow typing in the inline text editor, and there are enough of them that
    /// repeating the check per handler is how one gets missed. Returning without setting
    /// Handled lets the key continue on to the text box.
    /// </summary>
    private bool ToolKeysActive() =>
        Content?.XamlRoot is null || FocusManager.GetFocusedElement(Content.XamlRoot) is not TextBox;

    private void ToolAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs eventArgs)
    {
        if (!ToolKeysActive())
        {
            return;
        }

        var tool = sender.Key switch
        {
            VirtualKey.V => AnnotationTool.Select,
            VirtualKey.A => AnnotationTool.Arrow,
            VirtualKey.L => AnnotationTool.Line,
            VirtualKey.P => AnnotationTool.Pen,
            VirtualKey.H => AnnotationTool.Highlight,
            VirtualKey.R => AnnotationTool.Box,
            VirtualKey.E => AnnotationTool.Ellipse,
            VirtualKey.T => AnnotationTool.Text,
            VirtualKey.N => AnnotationTool.Step,
            VirtualKey.D => AnnotationTool.Redact,
            VirtualKey.F => AnnotationTool.Focus,
            VirtualKey.I => AnnotationTool.Eyedrop,
            VirtualKey.O => AnnotationTool.ReadText,
            VirtualKey.C => AnnotationTool.Crop,
            VirtualKey.X => AnnotationTool.Cut,
            _ => (AnnotationTool?)null,
        };

        if (tool is null)
        {
            return;
        }

        eventArgs.Handled = true;
        SelectTool_(tool.Value);
    }

    /// <summary>1, 2 and 3 pick Small, Medium and Large directly.</summary>
    private void SizeAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs eventArgs)
    {
        if (!ToolKeysActive())
        {
            return;
        }

        AnnotationSizeStep? size = sender.Key switch
        {
            VirtualKey.Number1 => AnnotationSizeStep.Small,
            VirtualKey.Number2 => AnnotationSizeStep.Medium,
            VirtualKey.Number3 => AnnotationSizeStep.Large,
            _ => null,
        };

        if (size is null)
        {
            return;
        }

        eventArgs.Handled = true;
        SetSize(size.Value);
    }

    private void InkAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs eventArgs)
    {
        if (!ToolKeysActive())
        {
            return;
        }

        var digit = (int)(sender.Key - VirtualKey.Number0);

        // Shift+7 is the eyedropper's slot. Until something has been sampled there is no ink
        // there, so the key arms the eyedropper instead of selecting nothing.
        if (digit == AnnotationPalette.Inks.Count + 1)
        {
            eventArgs.Handled = true;
            if (_customInk is null)
            {
                SelectTool_(AnnotationTool.Eyedrop);
            }
            else
            {
                _ink = _customInk;
                ApplyToolState();
            }

            return;
        }

        var ink = AnnotationPalette.ForKey(digit);
        if (ink is null)
        {
            return;
        }

        eventArgs.Handled = true;
        _ink = ink;
        ApplyToolState();
    }

    private void SaveAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs eventArgs)
    {
        // The inline text tool commits its label on Enter, so leave the key to the
        // editor while it has focus. Everywhere else Enter saves the screenshot,
        // whether or not anything was drawn on it.
        if (!ToolKeysActive())
        {
            return;
        }

        eventArgs.Handled = true;
        _ = SaveAsync();
    }

    private void UndoAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs eventArgs)
    {
        if (!ToolKeysActive())
        {
            return;
        }

        eventArgs.Handled = true;
        Undo();
    }

    private void RedoAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs eventArgs)
    {
        if (!ToolKeysActive())
        {
            return;
        }

        eventArgs.Handled = true;
        Redo();
    }

    private void CopyAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs eventArgs)
    {
        if (!ToolKeysActive())
        {
            // With a label open and nothing selected in it there is no text to copy, so
            // the key means the screenshot, label included.
            if (_textEditor is not { SelectionLength: 0 })
            {
                return;
            }
        }

        eventArgs.Handled = true;
        _ = CopyAsync();
    }

    /// <summary>
    /// Copies the recognised text. Deliberately its own key rather than sharing Ctrl+C:
    /// the screenshot is on the clipboard from the moment it is taken, and taking that
    /// away without being asked would break a promise the app makes everywhere else.
    /// </summary>
    private void CopyTextAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs eventArgs)
    {
        if (OcrPanel.Visibility != Visibility.Visible)
        {
            return;
        }

        eventArgs.Handled = true;
        CopyOcrText();
    }

    private void KeySheetAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs eventArgs)
    {
        eventArgs.Handled = true;
        ToggleKeySheet();
    }

    // -------------------------------------------------------------------------- output

    private async void Save_Click(object sender, RoutedEventArgs eventArgs) => await SaveAsync();

    private async void Copy_Click(object sender, RoutedEventArgs eventArgs) => await CopyAsync();

    private async Task SaveAsync()
    {
        if (_finished || !await _outputGate.WaitAsync(0))
        {
            return;
        }
        try
        {
            FinishText();
            StatusToolText.Text = "Saving…";
            var marks = _history.Visible;
            var transform = BuildTransform();
            var mode = SaveTarget.For(
                marksChanged: _history.HasVisibleMarks,
                geometryChanged: !Geometry.IsUntouched,
                origin: _origin);
            var temporary = UniqueExportPath();
            await Task.Run(() => AnnotationExport.Flatten(_source, marks, transform, temporary));

            if (mode == AnnotationSaveMode.Overwrite)
            {
                // A fresh capture may still be on its way to the disk. Overwriting before
                // it lands would race the commit's own move into place.
                if (!await CommittedAsync())
                {
                    try { File.Delete(temporary); } catch (IOException) { }
                    return;
                }

                File.Move(temporary, _path, true);
                _finished = true;
                _stopFollowing = true;
                Saved?.Invoke(this, EventArgs.Empty);
                Close();
                return;
            }

            _finished = true;
            _stopFollowing = true;
            SavedAsNewCapture?.Invoke(this, temporary);
            Close();
        }
        finally
        {
            _outputGate.Release();
        }
    }

    /// <summary>
    /// Waits for a fresh capture's file. False, with the reason in the status strip, if
    /// it could not be written — the editor stays open so the pixels are not lost.
    /// </summary>
    private async Task<bool> CommittedAsync()
    {
        try
        {
            await _committed;
            return true;
        }
        catch (Exception error)
        {
            StatusToolText.Text = $"NOT SAVED · the screenshot could not be written · {error.Message}";
            return false;
        }
    }

    private void BuildToolRail()
    {
        var columns = _constrainedLayout ? 3 : 2;
        for (var column = 0; column < columns; column++)
        {
            ToolRail.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        }
        for (var row = 0; row < (int)Math.Ceiling(16d / columns); row++)
        {
            ToolRail.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }

        var visibleTools = new (Button Button, AnnotationTool Tool)[]
        {
            (SelectTool, AnnotationTool.Select), (ArrowTool, AnnotationTool.Arrow),
            (LineTool, AnnotationTool.Line), (PenTool, AnnotationTool.Pen),
            (HighlightTool, AnnotationTool.Highlight), (BoxTool, AnnotationTool.Box),
            (EllipseTool, AnnotationTool.Ellipse), (TextTool, AnnotationTool.Text),
            (StepTool, AnnotationTool.Step), (RedactTool, AnnotationTool.Redact),
            (FocusTool, AnnotationTool.Focus), (EyedropTool, AnnotationTool.Eyedrop),
            (ReadTextTool, AnnotationTool.ReadText), (CropTool, AnnotationTool.Crop),
            (CutTool, AnnotationTool.Cut), (BackdropTool, AnnotationTool.Backdrop),
        };

        for (var index = 0; index < visibleTools.Length; index++)
        {
            var (button, tool) = visibleTools[index];
            ToolbarLeft.Children.Remove(button);
            button.Width = _constrainedLayout ? 48 : 116;
            button.Height = _constrainedLayout ? 36 : 40;
            if (!_constrainedLayout) AddToolLabel(button, AnnotationToolCatalog.Get(tool).Label);
            Grid.SetColumn(button, index % columns);
            Grid.SetRow(button, index / columns);
            ToolRail.Children.Add(button);
        }

        MoveToPanel(SwatchStrip, ToolbarLeft, SwatchHost);
        // A full row of seven in the wide rail; two rows in the three-column one.
        SwatchStrip.MaximumRowsOrColumns = _constrainedLayout ? 5 : 7;

        MoveToPanel(UndoButton, ToolbarLeft, ActionHost);
        MoveToPanel(RedoButton, ToolbarLeft, ActionHost);
        ActionHost.Children.Add(new Microsoft.UI.Xaml.Shapes.Rectangle
        {
            Style = (Style)Application.Current.Resources["ToolbarDivider"],
        });

        // The constrained layout keeps Pin and Copy as their icons; the status bar has
        // no room for labels there.
        MoveOutput(PinButton, _constrainedLayout ? null : "Pin");
        MoveOutput(CopyButton, _constrainedLayout ? null : "Copy");
        MoveOutput(KeepOriginalButton);
        MoveOutput(SaveButton);
        ToolbarRow.Visibility = Visibility.Collapsed;
    }

    private void ApplyConstrainedLayout()
    {
        AnnotationTitleBar.Height = 32;
        EditorBody.Padding = new Thickness(4);
        EditorBody.RowSpacing = 0;
        CanvasWell.Margin = new Thickness(4, 0, 0, 0);
        OcrPanel.Margin = new Thickness(4, 0, 0, 0);
        ToolRail.RowSpacing = 0;
        ToolRail.ColumnSpacing = 2;
        ToolRailBorder.Padding = new Thickness(0);
        RailStack.Spacing = 4;
        OcrPanel.Width = 160;
        OcrPanel.Padding = new Thickness(8);
        OcrActions.Orientation = Orientation.Vertical;
        SizeLabel.Visibility = Visibility.Collapsed;
        ColourLabel.Visibility = Visibility.Collapsed;
        ActionHost.Spacing = 4;
        // Keep the safety/state teaching visible when display scale forces this
        // layout. Pointer and in-progress geometry are secondary; active variant,
        // redaction recoverability, output size, and discard remain essential.
        StatusRow.ColumnSpacing = 8;
        StatusPointerText.Visibility = Visibility.Collapsed;
        StatusSizeText.Visibility = Visibility.Collapsed;
        StatusKeysButton.Visibility = Visibility.Collapsed;
        foreach (var button in ActionHost.Children.OfType<Button>()) button.MinHeight = 32;
    }

    private static void AddToolLabel(Button button, string label)
    {
        if (button.Content is not Grid content)
        {
            return;
        }

        var key = content.Children.OfType<TextBlock>()
            .LastOrDefault(text => Grid.GetColumn(text) == 1);
        content.ColumnDefinitions.Clear();
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        if (key is not null)
        {
            Grid.SetColumn(key, 2);
        }

        var title = new TextBlock
        {
            Text = label,
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        Grid.SetColumn(title, 1);
        content.Children.Add(title);
    }

    private static void MoveToPanel(UIElement child, Panel source, Panel destination)
    {
        source.Children.Remove(child);
        destination.Children.Add(child);
    }

    private void MoveOutput(Button button, string? label = null)
    {
        ToolbarRight.Children.Remove(button);
        button.MinHeight = 36;
        button.VerticalAlignment = VerticalAlignment.Center;
        if (label is not null)
        {
            button.Style = (Style)Application.Current.Resources["PocketQuietButton"];
            button.Content = label;
        }
        ActionHost.Children.Add(button);
    }

    private static string ToSentenceCase(string value) => value.Length == 0
        ? value
        : value[..1] + value[1..].ToLowerInvariant();

    /// <summary>
    /// Writes the marked-up image to a temporary file and asks for it to be copied,
    /// without closing the editor. The file has to be written first because the
    /// clipboard path reads it back.
    /// </summary>
    private async Task CopyAsync()
    {
        if (_finished || !await _outputGate.WaitAsync(0)) return;
        var temporary = UniqueExportPath();
        try
        {
            FinishText();
            StatusToolText.Text = "Copying…";
            var marks = _history.Visible;
            var transform = BuildTransform();
            await Task.Run(() => AnnotationExport.Flatten(_source, marks, transform, temporary));
            CopyRequested?.Invoke(this, temporary);
            StatusToolText.Text = "Copied · the original capture is unchanged";
            temporary = string.Empty;
        }
        finally
        {
            if (!string.IsNullOrEmpty(temporary)) try { File.Delete(temporary); } catch (IOException) { }
            _outputGate.Release();
        }
    }

    /// <summary>
    /// Schedules the clipboard image to catch up with the marks. A fresh shot is on the
    /// clipboard before anything is drawn on it, so without this a paste straight from
    /// the editor gives the bare screenshot, or whatever had been drawn by the last copy.
    /// </summary>
    private void FollowClipboard()
    {
        if (_history.Revision == _followedRevision)
        {
            return;
        }

        if (_followTimer is null)
        {
            _followTimer = DispatcherQueue.CreateTimer();
            _followTimer.Interval = ClipboardFollowDelay;
            _followTimer.IsRepeating = false;
            _followTimer.Tick += (_, _) => _ = RefreshClipboardAsync();
        }

        // Starting a running timer restarts it.
        _followTimer.Start();
    }

    /// <summary>
    /// Renders the current marks and replaces the clipboard image with them, repeating
    /// until it has caught up. Only ever replaces an image this editor put there: if the
    /// user has copied something else since, that stays.
    /// </summary>
    private async Task RefreshClipboardAsync()
    {
        _followTimer?.Stop();
        if (_following)
        {
            // The pass already running sees the newer revision and goes round again.
            return;
        }

        _following = true;
        try
        {
            while (!_stopFollowing && _followedRevision != _history.Revision)
            {
                await InitialCopy;
                var revision = _history.Revision;
                if (!Clipboard.HoldsCapture)
                {
                    _followedRevision = revision;
                    continue;
                }

                var temporary = UniqueExportPath();
                try
                {
                    var source = _followSource ??= new System.Drawing.Bitmap(_source);
                    var marks = _history.Visible;
                    var transform = BuildTransform();
                    await Task.Run(() => AnnotationExport.Flatten(source, marks, transform, temporary));

                    // A save or a newer mark overtook this render, so it is already stale.
                    if (_stopFollowing || revision != _history.Revision)
                    {
                        continue;
                    }

                    _followedRevision = revision;
                    if (!await Clipboard.RefreshAsync(temporary))
                    {
                        ClipboardFollowFailed?.Invoke(this, EventArgs.Empty);
                    }
                }
                catch (Exception)
                {
                    _followedRevision = revision;
                    ClipboardFollowFailed?.Invoke(this, EventArgs.Empty);
                }
                finally
                {
                    try { File.Delete(temporary); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                }
            }
        }
        finally
        {
            _following = false;
            ReleaseFollowSource();
        }
    }

    /// <summary>Lets go of the render copy once the window is gone and nothing is using it.</summary>
    private void ReleaseFollowSource()
    {
        if (_closed && !_following)
        {
            _followSource?.Dispose();
            _followSource = null;
        }
    }

    private async void Pin_Click(object sender, RoutedEventArgs eventArgs) => await PinAsync();

    private void PinAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs eventArgs)
    {
        if (!ToolKeysActive())
        {
            return;
        }

        eventArgs.Handled = true;
        _ = PinAsync();
    }

    /// <summary>
    /// Saves, then leaves the result on screen. Saving first is what makes the pin a
    /// reference to a real capture rather than to a temporary file that will be gone the
    /// next time the pin's Mark up button is pressed.
    /// </summary>
    private async Task PinAsync()
    {
        if (_finished || !await _outputGate.WaitAsync(0)) return;
        var temporary = UniqueExportPath();
        try
        {
            FinishText();
            StatusToolText.Text = "Preparing pin…";
            var transform = BuildTransform();
            var marks = _history.Visible;
            await Task.Run(() => AnnotationExport.Flatten(_source, marks, transform, temporary));
            _finished = true;
            PinExportRequested?.Invoke(this, temporary);
            temporary = string.Empty;
            Close();
        }
        finally
        {
            if (!string.IsNullOrEmpty(temporary)) try { File.Delete(temporary); } catch (IOException) { }
            _outputGate.Release();
        }
    }

    private string UniqueExportPath() => Path.Combine(
        Path.GetDirectoryName(_path)!,
        $".{Path.GetFileNameWithoutExtension(_path)}.{Guid.NewGuid():N}.annotated.png");

    private void Cancel_Click(object sender, RoutedEventArgs eventArgs) => Cancel();

    /// <summary>
    /// Throws the whole capture away. The file was written before this window opened, so
    /// this is the only way to undo having taken the shot — and it goes to the Recycle
    /// Bin, never a hard delete.
    /// </summary>
    private void Discard_Click(object sender, RoutedEventArgs eventArgs)
    {
        _finished = true;
        _stopFollowing = true;
        Discarded?.Invoke(this, EventArgs.Empty);
        Close();
    }

    /// <summary>
    /// Escape cancels whatever is in flight — an overlay, a drag, an open text box — and
    /// otherwise closes the editor keeping the original. It does not disarm the tool
    /// first: tools stay armed after a mark, so a stage that only returned to Select
    /// would make every close a double press.
    /// </summary>
    private void HandleEscape()
    {
        if (KeySheet.Visibility == Visibility.Visible)
        {
            KeySheet.Visibility = Visibility.Collapsed;
            return;
        }

        // Anything overlaid closes before the editor does, so Escape never skips past a
        // panel to discard the whole session.
        if (OcrPanel.Visibility == Visibility.Visible)
        {
            HideOcr();
            return;
        }

        if (_dragging)
        {
            _dragging = false;
            ClearPreview();
            if (_strokeVisual is not null)
            {
                DrawingSurface.Children.Remove(_strokeVisual);
            }

            _strokeVisual = null;
            _strokePoints = null;
            return;
        }

        if (_textEditor is not null)
        {
            // Typed text is dropped, nothing is committed, and the editor stays open:
            // Escape while typing means "not this label", not "not this screenshot".
            DrawingSurface.Children.Remove(_textEditor);
            _textEditor = null;
            _finishText = null;
            CanvasHost.Focus(FocusState.Programmatic);
            return;
        }

        Cancel();
    }

    private void Cancel()
    {
        _finished = true;
        Cancelled?.Invoke(this, EventArgs.Empty);
        Close();
    }

    // ------------------------------------------------------------------- conversions

    private static double SquaredDistance(Point first, Point second)
    {
        var dx = first.X - second.X;
        var dy = first.Y - second.Y;
        return (dx * dx) + (dy * dy);
    }

    private static AnnPoint ToAnn(Point point) => new(point.X, point.Y);

    private static Point ToXaml(AnnPoint point) => new(point.X, point.Y);

    private static Windows.UI.Color ToWinUi(AnnColor colour) =>
        Windows.UI.Color.FromArgb(colour.A, colour.R, colour.G, colour.B);
}

