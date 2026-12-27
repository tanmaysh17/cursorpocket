using CursorPocket.Core.Models;
using CursorPocket.Core.Services;
using CursorPocket_App.Services;
using Windows.System;

namespace CursorPocket.Tests;

public sealed class DirectCaptureShortcutTests
{
    [Theory]
    [InlineData('1', CaptureActionId.Region)]
    [InlineData('2', CaptureActionId.Window)]
    [InlineData('3', CaptureActionId.Display)]
    [InlineData('4', CaptureActionId.AllDisplays)]
    [InlineData('5', CaptureActionId.PreviousRegion)]
    [InlineData('6', CaptureActionId.Video)]
    [InlineData('7', CaptureActionId.RepeatVideo)]
    [InlineData('8', CaptureActionId.Audio)]
    [InlineData('9', CaptureActionId.Text)]
    [InlineData('0', CaptureActionId.Link)]
    public void Each_digit_starts_its_capture(char digit, CaptureActionId action)
    {
        Assert.Equal(action, DirectCaptureShortcuts.ActionFor(digit));
        Assert.Contains(
            new ScopedKey(VirtualKey.Number0 + (digit - '0'), Control: true, Alt: true),
            PaletteHotkeyService.DirectCaptureKeys);
    }

    [Fact]
    public void Every_direct_key_is_modified_and_command_mode_keys_are_untouched()
    {
        Assert.Equal(10, PaletteHotkeyService.DirectCaptureKeys.Length);
        Assert.All(PaletteHotkeyService.DirectCaptureKeys, key => Assert.True(key.Control && key.Alt && !key.Shift));
        Assert.Equal(12, PaletteHotkeyService.CommandModeKeys.Length);
        Assert.All(PaletteHotkeyService.CommandModeKeys, key => Assert.False(key.Control || key.Alt));
        Assert.Null(DirectCaptureShortcuts.ActionFor('S'));
    }

    [Fact]
    public void Refused_keys_are_named_and_a_clean_registration_says_nothing()
    {
        Assert.Null(DirectCaptureShortcuts.UnavailableNotice([]));

        var one = DirectCaptureShortcuts.UnavailableNotice(['3']);
        Assert.Equal("Ctrl+Alt+3 is unavailable", one?.Title);

        var several = DirectCaptureShortcuts.UnavailableNotice(['0', '1', '3']);
        Assert.Equal("3 direct shortcuts are unavailable", several?.Title);
        Assert.StartsWith("Ctrl+Alt+1, 3, 0", several?.Detail, StringComparison.Ordinal);
        Assert.Contains("Ctrl+Alt+1, 3, 0", several?.Explanation, StringComparison.Ordinal);
    }

    [Theory]
    // A second recording is refused, whichever kind is running.
    [InlineData(CaptureActionId.Video, false, false, true, false, DirectCaptureDecision.RecordingInProgress)]
    [InlineData(CaptureActionId.RepeatVideo, false, false, true, false, DirectCaptureDecision.RecordingInProgress)]
    [InlineData(CaptureActionId.RepeatVideo, false, false, false, true, DirectCaptureDecision.RecordingInProgress)]
    [InlineData(CaptureActionId.Audio, false, false, true, false, DirectCaptureDecision.RecordingInProgress)]
    // The audio key finishes a running note.
    [InlineData(CaptureActionId.Audio, false, false, false, true, DirectCaptureDecision.Run)]
    // Screenshots stay available while recording.
    [InlineData(CaptureActionId.Region, false, false, true, false, DirectCaptureDecision.Run)]
    // Setup holds the camera, so repeat brings it forward rather than fighting it.
    [InlineData(CaptureActionId.RepeatVideo, false, true, false, false, DirectCaptureDecision.ShowVideoSetup)]
    // One region selector at a time.
    [InlineData(CaptureActionId.Region, true, false, false, false, DirectCaptureDecision.Ignore)]
    [InlineData(CaptureActionId.Display, true, false, false, false, DirectCaptureDecision.Ignore)]
    [InlineData(CaptureActionId.Region, false, false, false, false, DirectCaptureDecision.Run)]
    public void A_key_pressed_at_a_bad_moment_does_no_harm(
        CaptureActionId action, bool selector, bool setup, bool video, bool audio, DirectCaptureDecision expected) =>
        Assert.Equal(expected, DirectCapturePolicy.Decide(action, selector, setup, video, audio));

    [Fact]
    public async Task Synthetic_copy_waits_until_the_shortcut_is_let_go()
    {
        var polls = 0;
        Task Delay(TimeSpan interval, CancellationToken token)
        {
            polls++;
            return Task.CompletedTask;
        }

        Assert.True(await ModifierKeyRelease.WaitAsync(_ => false, Delay));
        Assert.Equal(0, polls);

        // Alt comes up last.
        Assert.True(await ModifierKeyRelease.WaitAsync(key => key == 0x12 && polls < 5, Delay));
        Assert.Equal(5, polls);

        // Held for good: gives up rather than sending the wrong combination.
        Assert.False(await ModifierKeyRelease.WaitAsync(key => key == 0x11, Delay));
    }

    [Fact]
    public void Both_routes_share_one_dispatch_and_failures_are_shown()
    {
        var main = ReadFixture("MainWindow.xaml.cs.txt");
        var services = ReadFixture("AppServices.cs.txt");
        var context = ReadFixture("WindowContextService.cs.txt");

        Assert.Contains("await RunCaptureCommandAsync(command, source);", main, StringComparison.Ordinal);
        Assert.Contains("await RunCaptureCommandAsync(command, _lastSourceWindow);", main, StringComparison.Ordinal);
        // A selector that fails to open must not leave the digits switched off.
        var open = main.IndexOf("selector.Open(timeline, frozen);", StringComparison.Ordinal);
        Assert.Contains("_regionSelectorOpen = false;", main.Substring(open, 300), StringComparison.Ordinal);
        Assert.Contains("UnavailableNotice(App.Services.UnavailableDirectShortcuts)", main, StringComparison.Ordinal);
        Assert.Contains("UnavailableNotice(App.Services.UnavailableDirectShortcuts)", ReadFixture("MainPage.xaml.cs.txt"), StringComparison.Ordinal);
        Assert.Contains("x:Name=\"DirectShortcutProblem\"", ReadFixture("MainPage.xaml"), StringComparison.Ordinal);
        Assert.True(
            services.IndexOf("services.RegisterAvailableHotkey(", StringComparison.Ordinal) <
            services.IndexOf("services.RegisterDirectCaptureKeys(", StringComparison.Ordinal));
        Assert.Equal(3, context.Split("WaitForModifiersAsync(").Length - 1);
    }

    [Fact]
    public void Windows_reports_a_key_that_is_already_taken()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // An unlikely combination, so the test does not depend on the desktop it runs on.
        ScopedKey[] keys = [new(VirtualKey.F11, Shift: true, Control: true, Alt: true)];
        using var owner = new PaletteHotkeyService(keys, "CursorPocket.Tests.Owner");
        using var rival = new PaletteHotkeyService(keys, "CursorPocket.Tests.Rival");
        owner.SetEnabled(true);
        rival.SetEnabled(true);
        Assert.Empty(owner.UnavailableKeys);
        Assert.Equal(keys, rival.UnavailableKeys);

        owner.SetEnabled(false);
        rival.SetEnabled(false);
        rival.SetEnabled(true);
        Assert.Empty(rival.UnavailableKeys);
    }

    private static string ReadFixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));
}
