using CursorPocket.Core.Models;

namespace CursorPocket.Core.Services;

public enum DirectCaptureDecision
{
    Run,

    /// <summary>A region is already being chosen; that selection stays in charge.</summary>
    Ignore,

    /// <summary>Video setup is open and holds the camera, so it is brought forward instead.</summary>
    ShowVideoSetup,

    /// <summary>The recording already running has to finish first.</summary>
    RecordingInProgress,
}

/// <summary>
/// Whether a direct shortcut may start its capture now. Command mode is a deliberate stop
/// that the user can see; a direct key can be pressed at any moment, including twice by
/// accident, so starting a second recording has to be refused before it touches the HUD
/// or the camera self-view of the first.
/// </summary>
public static class DirectCapturePolicy
{
    public static DirectCaptureDecision Decide(
        CaptureActionId action,
        bool regionSelectorOpen,
        bool videoSetupOpen,
        bool videoActive,
        bool audioActive)
    {
        if (regionSelectorOpen)
        {
            return DirectCaptureDecision.Ignore;
        }

        return action switch
        {
            CaptureActionId.Video or CaptureActionId.RepeatVideo when videoActive || audioActive =>
                DirectCaptureDecision.RecordingInProgress,
            // The audio key toggles: with a note running it finishes and saves it.
            CaptureActionId.Audio when videoActive => DirectCaptureDecision.RecordingInProgress,
            CaptureActionId.RepeatVideo when videoSetupOpen => DirectCaptureDecision.ShowVideoSetup,
            _ => DirectCaptureDecision.Run,
        };
    }
}
