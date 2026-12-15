namespace CameraGuard.Core.Recording;

public enum RecordingState
{
    Stopped, Starting, RecordingPrimary, RecordingFallback, Reconnecting, Stopping, ErrorNoCamera
}

public enum RecordingEvent
{
    StartRequested,
    StartedPrimary,
    StartedFallback,
    CameraLost,
    RecoveredPrimary,
    RecoveredFallback,
    PreferredReturned,
    ReconnectTimeout,
    StopRequested,
    Stopped,
    FatalError
}

public sealed class RecordingStateMachine
{
    public RecordingState State { get; private set; } = RecordingState.Stopped;

    public RecordingState Apply(RecordingEvent evt)
    {
        State = (State, evt) switch
        {
            (RecordingState.Stopped, RecordingEvent.StartRequested) => RecordingState.Starting,
            (RecordingState.ErrorNoCamera, RecordingEvent.StartRequested) => RecordingState.Starting,
            (RecordingState.Starting, RecordingEvent.StartedPrimary) => RecordingState.RecordingPrimary,
            (RecordingState.Starting, RecordingEvent.StartedFallback) => RecordingState.RecordingFallback,
            (RecordingState.RecordingPrimary, RecordingEvent.CameraLost) => RecordingState.Reconnecting,
            (RecordingState.RecordingFallback, RecordingEvent.CameraLost) => RecordingState.Reconnecting,
            (RecordingState.Reconnecting, RecordingEvent.RecoveredPrimary) => RecordingState.RecordingPrimary,
            (RecordingState.Reconnecting, RecordingEvent.RecoveredFallback) => RecordingState.RecordingFallback,
            (RecordingState.RecordingFallback, RecordingEvent.PreferredReturned) => RecordingState.RecordingPrimary,
            (RecordingState.Reconnecting, RecordingEvent.ReconnectTimeout) => RecordingState.ErrorNoCamera,
            (_, RecordingEvent.StopRequested) => RecordingState.Stopping,
            (RecordingState.Stopping, RecordingEvent.Stopped) => RecordingState.Stopped,
            (_, RecordingEvent.FatalError) => RecordingState.ErrorNoCamera,
            _ => State
        };
        return State;
    }
}
