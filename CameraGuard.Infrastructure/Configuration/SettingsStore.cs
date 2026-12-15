using System.Text.Json;
using CameraGuard.Core.Configuration;


namespace CameraGuard.Infrastructure.Configuration;


public sealed record SettingsLoadResult(AppSettings Settings, bool Recovered, string? RecoveryMessage = null);


public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };


    private readonly string _path;
    private string BackupPath => _path + ".bak";


    public SettingsStore(string path) => _path = path;


    public async Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default)
        => (await LoadWithRecoveryAsync(cancellationToken)).Settings;


    public async Task<SettingsLoadResult> LoadWithRecoveryAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_path))
            return new SettingsLoadResult(new AppSettings(), false);


        try
        {
            return new SettingsLoadResult(await ReadAsync(_path, cancellationToken), false);
        }
        catch (Exception primaryEx) when (primaryEx is JsonException or IOException or UnauthorizedAccessException)
        {
            var stamp = DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss");
            var corruptPath = _path + $".corrupt-{stamp}";
            try { File.Copy(_path, corruptPath, overwrite: false); } catch { }
            // Retira o primário inválido do caminho para não sobrescrever um .bak bom durante SaveAsync.
            try { File.Delete(_path); } catch { }


            if (File.Exists(BackupPath))
            {
                try
                {
                    var backup = await ReadAsync(BackupPath, cancellationToken);
                    await SaveAsync(backup, cancellationToken);
                    return new SettingsLoadResult(backup, true,
                        $"Configuração principal inválida; backup restaurado. Cópia preservada em {corruptPath}.");
                }
                catch { /* fallback para padrão abaixo */ }
            }


            var defaults = new AppSettings();
            await SaveAsync(defaults, cancellationToken);
            return new SettingsLoadResult(defaults, true,
                $"Configuração inválida e sem backup utilizável; padrões restaurados. Cópia preservada em {corruptPath}.");
        }
    }


    public async Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);


        settings.ConfigVersion = Math.Max(settings.ConfigVersion, 18);
        var tmp = _path + ".tmp";
        await using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 8192, FileOptions.WriteThrough))
        {
            await JsonSerializer.SerializeAsync(stream, settings, JsonOptions, cancellationToken);
            await stream.FlushAsync(cancellationToken);
        }


        // Mantém a última configuração conhecida como boa antes de promover o novo arquivo.
        if (File.Exists(_path)) File.Copy(_path, BackupPath, overwrite: true);
        File.Move(tmp, _path, overwrite: true);
    }


    private static async Task<AppSettings> ReadAsync(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        var settings = await JsonSerializer.DeserializeAsync<AppSettings>(stream, JsonOptions, ct)
                       ?? throw new JsonException("Configuração vazia.");


        // Migração v14 -> v15: o antigo padrão de 30 GB livres era adequado ao modelo
        // baseado apenas em pressão de disco. No novo modo por cota local (20 GB por padrão),
        // usa-se uma reserva de segurança menor para notebooks de 64 GB.
        if (settings.ConfigVersion < 15 && settings.Storage.MinimumFreeSpaceGB == 30)
            settings.Storage.MinimumFreeSpaceGB = 8;


        // Migração v15 -> v16: o perfil Equilibrado passa a 25 fps para deixar
        // movimento e playback mais naturais. Só altera a combinação exata do preset antigo.
        if (settings.ConfigVersion < 16 &&
            string.Equals(settings.Recording.QualityPreset, "balanced", StringComparison.OrdinalIgnoreCase) &&
            settings.Recording.Width == 1920 && settings.Recording.Height == 1080 &&
            settings.Recording.Fps == 20 && settings.Recording.VideoBitrateKbps == 1800)
        {
            settings.Recording.Fps = 25;
        }


        // Migração v16 -> v17: preservar a build R016.12 já validada. Instalações
        // existentes começam com o modo adaptativo desligado até o usuário optar
        // explicitamente por ele. Novas instalações usam os defaults do AppSettings.
        if (settings.ConfigVersion < 17)
        {
            settings.Recording.AdaptiveRecordingEnabled = false;
            settings.Recording.AdaptiveMinFps = 2;
            settings.Recording.AdaptiveMotionProfile = "balanced";
            settings.Recording.AdaptiveKeyframeSeconds = 10;
            settings.Recording.LowMemoryMode = false;
        }




        // Migração v17 -> v18: introduz arquivo contínuo opcional em pasta
        // sincronizada, mantendo instalações existentes no comportamento local
        // até o usuário habilitar explicitamente o recurso.
        if (settings.ConfigVersion < 18)
        {
            settings.Storage.CloudArchiveEnabled = false;
            settings.Storage.CloudArchiveDirectory ??= string.Empty;
            settings.Storage.RemoveLocalAfterArchive = true;
            settings.Storage.CloudArchiveBufferGB = settings.Storage.CloudArchiveBufferGB <= 0 ? 4 : settings.Storage.CloudArchiveBufferGB;
            settings.Storage.PlaybackCacheGB = settings.Storage.PlaybackCacheGB <= 0 ? 2 : settings.Storage.PlaybackCacheGB;
        }

        settings.ConfigVersion = Math.Max(settings.ConfigVersion, 18);
        return settings;
    }
}