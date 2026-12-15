namespace CameraGuard.Recording.Devices;

public enum DeviceContinuityAction
{
    None,
    RestartSameCamera,
    RecoverCamera
}

public sealed record DeviceContinuityPlan(
    DeviceContinuityAction Action,
    CaptureDevice? Camera,
    CaptureDevice? Microphone,
    string Reason);

public static class DeviceContinuityPlanner
{
    public static DeviceContinuityPlan PlanAfterUnexpectedExit(
        CaptureDevice? currentCamera,
        CaptureDevice? currentMicrophone,
        IReadOnlyList<CaptureDevice> discovered,
        SelectedDevices selected)
    {
        if (currentCamera is null)
            return new(DeviceContinuityAction.RecoverCamera, null, null, "no-current-camera");

        var cameraStillPresent = FindEquivalent(currentCamera, discovered.Where(x => x.Kind == CaptureDeviceKind.Camera));
        if (cameraStillPresent is null)
            return new(DeviceContinuityAction.RecoverCamera, null, null, "camera-disappeared");

        var selectedMic = selected.Microphone;
        var micStillPresent = currentMicrophone is null
            ? null
            : FindEquivalent(currentMicrophone, discovered.Where(x => x.Kind == CaptureDeviceKind.Microphone));

        if (currentMicrophone is not null && micStillPresent is null)
            return new(DeviceContinuityAction.RestartSameCamera, cameraStillPresent, selectedMic, "microphone-disappeared");

        return new(DeviceContinuityAction.RestartSameCamera, cameraStillPresent, selectedMic ?? micStillPresent, "ffmpeg-exit-camera-present");
    }

    public static DeviceContinuityPlan PlanWhileRunning(
        CaptureDevice? currentCamera,
        CaptureDevice? currentMicrophone,
        IReadOnlyList<CaptureDevice> discovered,
        SelectedDevices selected)
    {
        if (currentCamera is null)
            return new(DeviceContinuityAction.None, null, null, "no-active-camera");

        var cameraStillPresent = FindEquivalent(currentCamera, discovered.Where(x => x.Kind == CaptureDeviceKind.Camera));
        if (cameraStillPresent is null)
            return new(DeviceContinuityAction.RecoverCamera, null, null, "camera-disappeared");

        if (currentMicrophone is not null)
        {
            var micStillPresent = FindEquivalent(currentMicrophone, discovered.Where(x => x.Kind == CaptureDeviceKind.Microphone));
            if (micStillPresent is null)
                return new(DeviceContinuityAction.RestartSameCamera, cameraStillPresent, selected.Microphone, "microphone-disappeared");
        }

        return new(DeviceContinuityAction.None, cameraStillPresent, currentMicrophone, "healthy");
    }

    private static CaptureDevice? FindEquivalent(CaptureDevice current, IEnumerable<CaptureDevice> candidates)
        // R016.8: nomes amigáveis podem se repetir. Continuidade só considera a identidade
        // descoberta; trocar silenciosamente para outro dispositivo homônimo mascara falha.
        => candidates.FirstOrDefault(x => string.Equals(x.Id, current.Id, StringComparison.OrdinalIgnoreCase));
}
