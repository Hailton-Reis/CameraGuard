using CameraGuard.Core.Configuration;

namespace CameraGuard.Recording.Devices;

public sealed record SelectedDevices(
    CaptureDevice? Camera,
    CaptureDevice? Microphone,
    bool CameraIsPreferred,
    bool MicrophoneIsPreferred);

public sealed class DeviceSelectionService
{
    public SelectedDevices Select(AppSettings settings, IReadOnlyList<CaptureDevice> discovered)
    {
        var cameras = discovered.Where(x => x.Kind == CaptureDeviceKind.Camera).ToArray();
        var microphones = discovered.Where(x => x.Kind == CaptureDeviceKind.Microphone).ToArray();

        var camera = SelectByPriority(settings.Devices.Cameras, cameras);
        var microphone = settings.Recording.AudioEnabled
            ? SelectByPriority(settings.Devices.Microphones, microphones)
            : null;

        return new SelectedDevices(
            camera,
            microphone,
            IsTopPreference(settings.Devices.Cameras, camera),
            IsTopPreference(settings.Devices.Microphones, microphone));
    }

    private static CaptureDevice? SelectByPriority(
        IEnumerable<DevicePreference> preferences,
        IReadOnlyList<CaptureDevice> devices)
    {
        var byId = devices.ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase);
        var byUniqueName = devices.GroupBy(x => x.FriendlyName, StringComparer.OrdinalIgnoreCase)
                                  .Where(g => g.Count() == 1)
                                  .ToDictionary(g => g.Key, g => g.Single(), StringComparer.OrdinalIgnoreCase);

        foreach (var pref in preferences.Where(x => x.Enabled).OrderBy(x => x.Priority))
        {
            if (byId.TryGetValue(pref.Id, out var exact))
                return exact;

            // Nome é apenas compatibilidade para preferências antigas e só é seguro se
            // houver uma única ocorrência. IDs |dup=N nunca caem para outro dispositivo.
            if (!pref.Id.Contains("|dup=", StringComparison.OrdinalIgnoreCase) &&
                byUniqueName.TryGetValue(pref.Name, out var fallbackByName))
                return fallbackByName;
        }

        // Primeira execução: se ainda não há prioridades salvas, oferece a primeira fonte disponível.
        return !preferences.Any() ? devices.FirstOrDefault() : null;
    }

    private static bool IsTopPreference(IEnumerable<DevicePreference> preferences, CaptureDevice? selected)
    {
        if (selected is null) return false;
        var first = preferences.Where(x => x.Enabled).OrderBy(x => x.Priority).FirstOrDefault();
        if (first is null) return true;
        return string.Equals(first.Id, selected.Id, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(first.Name, selected.FriendlyName, StringComparison.OrdinalIgnoreCase);
    }
}
