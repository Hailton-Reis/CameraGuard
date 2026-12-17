namespace CameraGuard.Core.Configuration;


public sealed class AppSettings
{
    public int ConfigVersion { get; set; } = 18;
    public RecordingSettings Recording { get; init; } = new();
    public DeviceSettings Devices { get; init; } = new();
    public StorageSettings Storage { get; init; } = new();
    public ApplicationSettings Application { get; init; } = new();
}


public sealed class RecordingSettings
{
    public int Width { get; set; } = 1920;
    public int Height { get; set; } = 1080;
    public int Fps { get; set; } = 20;
    public int FragmentSeconds { get; set; } = 10;
    public int StallWatchdogSeconds { get; set; } = 35;
    public string QualityPreset { get; set; } = "balanced";
    public int VideoBitrateKbps { get; set; } = 1800;
    public int VideoMaxBitrateKbps { get; set; } = 2800;
    public string PreferredCodec { get; set; } = "hevc";
    public string FallbackCodec { get; set; } = "h264";
    public bool AudioEnabled { get; set; } = true;
    public int AudioBitrateKbps { get; set; } = 64;
    public int AudioChannels { get; set; } = 1;
    public bool TimestampOverlay { get; set; } = true;


    // R016.13: modo de vigilância adaptativa. Mantém a resolução e reduz
    // quadros redundantes antes do timestamp para economizar armazenamento.
    public bool AdaptiveRecordingEnabled { get; set; } = true;
    public int AdaptiveMinFps { get; set; } = 2;
    public string AdaptiveMotionProfile { get; set; } = "balanced";
    public int AdaptiveKeyframeSeconds { get; set; } = 10;


    // Reduz buffers de captura para máquinas com pouca RAM. Não altera a
    // resolução nem cria lacunas na linha do tempo.
    public bool LowMemoryMode { get; set; }
}


public sealed class DeviceSettings
{
    public int CameraReconnectTimeoutSeconds { get; set; } = 180;
    public bool ReturnToPreferredCamera { get; set; } = true;
    public List<DevicePreference> Cameras { get; set; } = [];
    public List<DevicePreference> Microphones { get; set; } = [];
}


public sealed record DevicePreference(string Id, string Name, int Priority, bool Enabled = true);


public sealed class StorageSettings
{
    public string RootDirectory { get; set; } = string.Empty;


    // "space" (padrão/recomendado): mantém o uso local abaixo de MaxLocalStorageGB.
    // "days": mantém apenas a janela definida em RetentionDays.
    public string RetentionMode { get; set; } = "space";
    public int RetentionDays { get; set; } = 30;
    public int MaxLocalStorageGB { get; set; } = 20;


    // Reserva de segurança do Windows. Atua independentemente do modo de retenção.
    public int MinimumFreeSpaceGB { get; set; } = 8;
    public int ProtectLastClassMinutes { get; set; } = 90;


    // Backup diário: a pasta pode ser uma pasta sincronizada pelo Google Drive Desktop.
    public bool BackupEnabled { get; set; }
    public string BackupDirectory { get; set; } = string.Empty;
    public bool RequireBackupBeforeDelete { get; set; } = true;


    // Arquivo contínuo: a captura permanece no buffer local e arquivos fechados
    // são espelhados para uma pasta gerenciada por nuvem (ex.: Google Drive Desktop).
    public bool CloudArchiveEnabled { get; set; }
    public string CloudArchiveDirectory { get; set; } = string.Empty;
    public bool RemoveLocalAfterArchive { get; set; } = true;
    public int CloudArchiveBufferGB { get; set; } = 4;
    public int PlaybackCacheGB { get; set; } = 2;
}


public sealed class ApplicationSettings
{
    public bool FirstRunCompleted { get; set; }
    public bool StartWithWindows { get; set; } = true;
    public bool StartMinimized { get; set; } = true;
    public bool AutoStartRecording { get; set; }
    public bool PreventSleepWhileRecording { get; set; } = true;
    public bool AllowDisplayOff { get; set; } = true;
    public bool BatterySafetyEnabled { get; set; } = true;
    public int BatteryStopPercent { get; set; } = 7;
}