using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Globalization;
using System.Text.RegularExpressions;
using CameraGuard.Core.Configuration;


namespace CameraGuard.Infrastructure.Storage;


public sealed record PlaybackTimelinePoint(
    TimeSpan Offset,
    TimeSpan Duration,
    DateTimeOffset ProgramTime);


public sealed record DailyRecordingEntry(
    DateTime Date,
    string ManifestPath,
    string DirectoryPath,
    TimeSpan Duration,
    long MediaBytes,
    int FragmentCount,
    DateTime LastWriteTime,
    IReadOnlyList<PlaybackTimelinePoint> Timeline,
    string StorageLocation = "Local")
{
    public double MediaGiB => MediaBytes / 1024d / 1024d / 1024d;
    public bool IsCloudArchived => StorageLocation.Equals("Nuvem", StringComparison.OrdinalIgnoreCase);
}


public sealed record PreparedPlayback(
    string MediaPath,
    TimeSpan WindowStart,
    TimeSpan Duration,
    TimeSpan TotalDuration,
    string CacheKey,
    DailyRecordingEntry Entry);


public sealed class RecordingLibraryService
{
    private sealed record PlaybackSnapshot(string Path, TimeSpan Start, TimeSpan Duration);


    private sealed record HlsSegment(
        TimeSpan Offset,
        TimeSpan Duration,
        DateTimeOffset? ProgramTime,
        string MapLine,
        bool DiscontinuityBefore,
        string ExtInfLine,
        string UriLine);


    private static readonly Regex ManifestDate = new(@"(?<day>\d{2})-(?<month>\d{2})-(?<year>\d{4})", RegexOptions.Compiled);
    private static readonly Regex MapUri = new(@"URI=""(?<uri>[^""]+)""", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly TimeSpan PlaybackWindow = TimeSpan.FromMinutes(10);
    private readonly string _root;
    private readonly string? _archiveRoot;
    private readonly string? _ffmpegPath;
    private readonly string? _playbackCacheDirectory;
    private readonly StorageSettings? _storageSettings;
    public string LastPlaybackMode { get; private set; } = "não iniciado";


    public RecordingLibraryService(
        string root,
        string? ffmpegPath = null,
        StorageSettings? storageSettings = null,
        string? archiveRoot = null,
        string? playbackCacheDirectory = null)
    {
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        _archiveRoot = string.IsNullOrWhiteSpace(archiveRoot)
            ? null
            : Path.TrimEndingDirectorySeparator(Path.GetFullPath(archiveRoot));
        _ffmpegPath = string.IsNullOrWhiteSpace(ffmpegPath) ? null : ffmpegPath;
        _storageSettings = storageSettings;
        _playbackCacheDirectory = playbackCacheDirectory;
    }


    public IReadOnlyList<DailyRecordingEntry> ListDays()
    {
        var all = new List<DailyRecordingEntry>();
        AddEntriesFromRoot(_root, "Local", all);
        if (!string.IsNullOrWhiteSpace(_archiveRoot) &&
            !string.Equals(_archiveRoot, _root, StringComparison.OrdinalIgnoreCase))
        {
            AddEntriesFromRoot(_archiveRoot, "Nuvem", all);
        }

        var today = DateTime.Today;
        return all
            .GroupBy(x => x.Date.Date)
            .Select(group =>
            {
                var candidates = group.ToArray();
                if (group.Key == today)
                    return candidates.FirstOrDefault(x => !x.IsCloudArchived)
                           ?? candidates.OrderByDescending(x => x.Duration).ThenByDescending(x => x.LastWriteTime).First();

                var cloud = candidates.Where(x => x.IsCloudArchived)
                    .OrderByDescending(x => x.Duration)
                    .ThenByDescending(x => x.LastWriteTime)
                    .FirstOrDefault();
                return cloud
                       ?? candidates.OrderByDescending(x => x.Duration).ThenByDescending(x => x.LastWriteTime).First();
            })
            .OrderByDescending(x => x.Date)
            .ThenByDescending(x => x.LastWriteTime)
            .ToArray();
    }


    private static void AddEntriesFromRoot(string root, string storageLocation, List<DailyRecordingEntry> result)
    {
        if (!Directory.Exists(root)) return;
        IEnumerable<string> manifests;
        try { manifests = Directory.EnumerateFiles(root, "ASSISTIR_DIA*.m3u8", SearchOption.AllDirectories).ToArray(); }
        catch { return; }

        foreach (var manifest in manifests)
        {
            try { result.Add(ReadEntryCore(manifest, storageLocation)); }
            catch { /* Um dia parcialmente corrompido não deve impedir a listagem dos demais. */ }
        }
    }


    public DailyRecordingEntry ReadEntry(string manifestPath)
        => ReadEntryCore(
            manifestPath,
            !string.IsNullOrWhiteSpace(_archiveRoot) &&
            Path.GetFullPath(manifestPath).StartsWith(_archiveRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                ? "Nuvem"
                : "Local");


    private static DailyRecordingEntry ReadEntryCore(string manifestPath, string storageLocation)
    {
        var manifest = new FileInfo(manifestPath);
        if (!manifest.Exists) throw new FileNotFoundException("Manifesto diário não encontrado.", manifestPath);
        var dayDirectory = manifest.DirectoryName ?? throw new InvalidOperationException("Diretório diário inválido.");


        long bytes = 0;
        var fragments = 0;
        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var segments = ParseSegments(manifestPath);


        foreach (var raw in File.ReadLines(manifestPath))
        {
            var line = raw.Trim();
            if (line.StartsWith("#EXT-X-MAP:", StringComparison.OrdinalIgnoreCase))
            {
                var match = MapUri.Match(line);
                if (match.Success)
                {
                    var path = ResolvePlaylistPath(dayDirectory, match.Groups["uri"].Value);
                    if (path is not null) referenced.Add(path);
                }
                continue;
            }


            if (line.Length == 0 || line.StartsWith('#')) continue;
            var fragmentPath = ResolvePlaylistPath(dayDirectory, line);
            if (fragmentPath is null) continue;
            referenced.Add(fragmentPath);
            if (fragmentPath.EndsWith(".m4s", StringComparison.OrdinalIgnoreCase)) fragments++;
        }


        foreach (var path in referenced)
        {
            try
            {
                var info = new FileInfo(path);
                if (info.Exists) bytes += info.Length;
            }
            catch { }
        }


        var duration = TimeSpan.FromTicks(segments.Sum(x => x.Duration.Ticks));
        var timeline = segments
            .Where(x => x.ProgramTime is not null)
            .Select(x => new PlaybackTimelinePoint(x.Offset, x.Duration, x.ProgramTime!.Value))
            .ToArray();


        return new DailyRecordingEntry(
            ParseDate(manifest.Name, manifest.LastWriteTime.Date),
            manifest.FullName,
            dayDirectory,
            duration,
            bytes,
            fragments,
            manifest.LastWriteTime,
            timeline,
            storageLocation);
    }


    public Task<PreparedPlayback> PreparePlaybackAsync(
        DailyRecordingEntry entry,
        CancellationToken cancellationToken = default)
        => PreparePlaybackAsync(entry, TimeSpan.Zero, cancellationToken);


    public async Task<PreparedPlayback> PreparePlaybackAsync(
        DailyRecordingEntry entry,
        TimeSpan requestedPosition,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(entry.ManifestPath))
            throw new FileNotFoundException("A gravação diária não existe mais.", entry.ManifestPath);
        if (_ffmpegPath is null || !File.Exists(_ffmpegPath))
            throw new FileNotFoundException("FFmpeg embarcado não foi encontrado; o CameraGuard Player precisa dele para montar a janela de reprodução.");
        if (entry.Duration <= TimeSpan.Zero)
            throw new InvalidOperationException("A gravação selecionada ainda não possui duração reproduzível.");


        var clampedPosition = requestedPosition;
        if (clampedPosition < TimeSpan.Zero) clampedPosition = TimeSpan.Zero;
        if (clampedPosition >= entry.Duration)
            clampedPosition = entry.Duration - TimeSpan.FromMilliseconds(Math.Min(250, entry.Duration.TotalMilliseconds));


        // A janela precisa respeitar descontinuidades/epochs. Remuxar duas epochs com
        // timestamps independentes em um único MP4 pode fazer o MediaElement buscar o
        // trecho errado mesmo quando a linha do tempo global está correta.
        var sw = Stopwatch.StartNew();
        WritePlayerEvent("playback.window.prepare.start", $"manifest={entry.ManifestPath}; requested={requestedPosition}");
        var cacheDirectory = GetPlaybackCacheDirectory();
        Directory.CreateDirectory(cacheDirectory);
        CleanupOldPlaybackCache(cacheDirectory, GetPlaybackCacheLimitGiB());
        var snapshot = CreatePlaybackWindowSnapshot(entry, clampedPosition, PlaybackWindow);
        try
        {
            var mediaPath = await CreateSeekablePlaybackProxyAsync(entry, snapshot.Path, snapshot.Start, snapshot.Duration, cancellationToken);
            var cacheKey = Path.GetFileNameWithoutExtension(mediaPath);
            LastPlaybackMode = entry.IsCloudArchived
                ? "CameraGuard Player (nuvem • cache local)"
                : "CameraGuard Player (janela MP4 por epoch)";
            WritePlayerEvent("playback.window.prepare.ready", $"media={mediaPath}; start={snapshot.Start}; duration={snapshot.Duration}; elapsedMs={sw.ElapsedMilliseconds}; bytes={new FileInfo(mediaPath).Length}");
            return new PreparedPlayback(mediaPath, snapshot.Start, snapshot.Duration, entry.Duration, cacheKey, entry);
        }
        finally
        {
            TryDeleteSnapshot(snapshot.Path);
        }
    }


    public async Task<string?> GetThumbnailAsync(
        DailyRecordingEntry entry,
        TimeSpan position,
        CancellationToken cancellationToken = default)
    {
        if (_ffmpegPath is null || !File.Exists(_ffmpegPath) || !File.Exists(entry.ManifestPath)) return null;
        if (entry.Duration <= TimeSpan.Zero) return null;


        var clamped = position;
        if (clamped < TimeSpan.Zero) clamped = TimeSpan.Zero;
        if (clamped >= entry.Duration)
            clamped = entry.Duration - TimeSpan.FromMilliseconds(Math.Min(100, entry.Duration.TotalMilliseconds));


        var bucketSeconds = Math.Max(0, (int)Math.Floor(clamped.TotalSeconds / 2d) * 2);
        var stamp = File.GetLastWriteTimeUtc(entry.ManifestPath).Ticks;
        var thumbKey = $"{entry.Date:yyyy-MM-dd}_{stamp}";
        var cacheDirectory = GetPlaybackCacheDirectory();
        var directory = Path.Combine(cacheDirectory, "thumbs", thumbKey);
        Directory.CreateDirectory(directory);
        var output = Path.Combine(directory, $"thumb-{bucketSeconds:000000}.jpg");
        if (File.Exists(output) && new FileInfo(output).Length > 0)
        {
            try { File.SetLastWriteTimeUtc(output, DateTime.UtcNow); } catch { }
            CleanupOldPlaybackCache(cacheDirectory, GetPlaybackCacheLimitGiB());
            return output;
        }


        var segmentSnapshot = CreateThumbnailSnapshot(entry, TimeSpan.FromSeconds(bucketSeconds), out var offsetInsideSegment);
        try
        {
            var partial = output + ".partial.jpg";
            try { if (File.Exists(partial)) File.Delete(partial); } catch { }


            var psi = NewFfmpegProcess();
            foreach (var arg in new[]
            {
                "-hide_banner", "-loglevel", "error", "-y",
                "-ss", offsetInsideSegment.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture),
                "-protocol_whitelist", "file,crypto,data",
                "-i", segmentSnapshot,
                "-frames:v", "1",
                "-vf", "scale=320:-2",
                "-q:v", "4",
                "-an",
                partial
            })
                psi.ArgumentList.Add(arg);


            using var process = Process.Start(psi);
            if (process is null) return null;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                TryKillProcessTree(process);
                if (cancellationToken.IsCancellationRequested) throw new OperationCanceledException(cancellationToken);
                return null;
            }


            _ = await stdout;
            var error = await stderr;
            if (process.ExitCode != 0 || !File.Exists(partial) || new FileInfo(partial).Length == 0)
            {
                WritePlayerEvent("thumbnail.ffmpeg.failed", $"exit={process.ExitCode}; at={bucketSeconds}; {FirstMeaningfulLine(error)}");
                try { if (File.Exists(partial)) File.Delete(partial); } catch { }
                return null;
            }


            File.Move(partial, output, overwrite: true);
            try { File.SetLastWriteTimeUtc(output, DateTime.UtcNow); } catch { }
            CleanupOldPlaybackCache(cacheDirectory, GetPlaybackCacheLimitGiB());
            return output;
        }
        finally
        {
            TryDeleteSnapshot(segmentSnapshot);
        }

    }


    // Mantido como fallback/diagnóstico. A UI padrão usa CameraGuardPlayerForm.
    public async Task PlayAsync(DailyRecordingEntry entry, CancellationToken cancellationToken = default)
    {
        var prepared = await PreparePlaybackAsync(entry, TimeSpan.Zero, cancellationToken);
        OpenExternalPlayer(prepared);
    }


    public void OpenExternalPlayer(PreparedPlayback prepared)
    {
        var vlc = FindVlc();
        if (vlc is not null)
        {
            var psi = new ProcessStartInfo { FileName = vlc, UseShellExecute = false };
            psi.ArgumentList.Add("--start-time=0");
            psi.ArgumentList.Add(prepared.MediaPath);
            Process.Start(psi);
            return;
        }


        Process.Start(new ProcessStartInfo { FileName = prepared.MediaPath, UseShellExecute = true });
    }



// R03: explicit, bounded A-B cut of ONE already prepared epoch/window.
// No new permission to read HLS roots, other recordings or arbitrary URLs.
// Cross-window cuts must be requested separately; never silently truncate.
public async Task<string> ExportMarkedRangeAsync(
    PreparedPlayback prepared,
    TimeSpan markA,
    TimeSpan markB,
    string destinationPath,
    CancellationToken cancellationToken = default)
{
    ArgumentNullException.ThrowIfNull(prepared);
    cancellationToken.ThrowIfCancellationRequested();
    if (string.IsNullOrWhiteSpace(destinationPath))
        throw new ArgumentException("Escolha o destino do MP4.", nameof(destinationPath));
    if (markA < TimeSpan.Zero || markB <= markA || markB > prepared.TotalDuration)
        throw new ArgumentOutOfRangeException(nameof(markB), "Intervalo A-B fora da gravacao.");
    var clipDuration = markB - markA;
    if (clipDuration < TimeSpan.FromMilliseconds(200) || clipDuration > TimeSpan.FromMinutes(2))
        throw new InvalidOperationException("O corte A-B deve ter entre 0,2 e 120 segundos neste ensaio.");
    if (markA < prepared.WindowStart || markB > prepared.WindowStart + prepared.Duration)
        throw new InvalidOperationException("O intervalo A-B atravessa janelas/epochs. Nenhum recorte parcial foi gerado; selecione A e B dentro da mesma janela.");
    if (_ffmpegPath is null || !File.Exists(_ffmpegPath))
        throw new FileNotFoundException("FFmpeg do CameraGuard indisponivel.");

    var cacheRoot = GetPlaybackCacheDirectory();
    var source = Path.GetFullPath(prepared.MediaPath);
    var destination = Path.GetFullPath(destinationPath);
    if (!IsBelowDirectory(source, cacheRoot) ||
        !source.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ||
        !File.Exists(source) || new FileInfo(source).Length == 0)
        throw new InvalidOperationException("A janela de origem nao pertence ao cache privado.");
    if (!File.Exists(prepared.Entry.ManifestPath) ||
        !(IsBelowDirectory(prepared.Entry.ManifestPath, _root) ||
          (_archiveRoot is not null && IsBelowDirectory(prepared.Entry.ManifestPath, _archiveRoot))))
        throw new InvalidOperationException("A gravação não corresponde ao catalogo autorizado.");
    if (!Path.GetExtension(destination).Equals(".mp4", StringComparison.OrdinalIgnoreCase) ||
        IsBelowDirectory(destination, _root) ||
        (_archiveRoot is not null && IsBelowDirectory(destination, _archiveRoot)) ||
        IsBelowDirectory(destination, cacheRoot))
        throw new InvalidOperationException("Selecione um destino MP4 fora das gravacoes e do cache.");
    var targetDirectory = Path.GetDirectoryName(destination);
    if (string.IsNullOrWhiteSpace(targetDirectory) || !Directory.Exists(targetDirectory) ||
        File.Exists(destination) || File.Exists(destination + ".sha256"))
        throw new IOException("O destino nao existe ou ja esta ocupado. Escolha outro nome.");

    Directory.CreateDirectory(cacheRoot);
    var clip = Path.Combine(cacheRoot, "abcut_" + Guid.NewGuid().ToString("N") + ".mp4");
    try
    {
        var psi = NewFfmpegProcess();
        psi.RedirectStandardOutput = false;
        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-nostdin");
        psi.ArgumentList.Add("-loglevel");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-xerror");
        psi.ArgumentList.Add("-ss");
        psi.ArgumentList.Add((markA - prepared.WindowStart).TotalSeconds.ToString("0.000", CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(source);
        psi.ArgumentList.Add("-t");
        psi.ArgumentList.Add(clipDuration.TotalSeconds.ToString("0.000", CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("-map");
        psi.ArgumentList.Add("0:v:0");
        psi.ArgumentList.Add("-map");
        psi.ArgumentList.Add("0:a:0?");
        psi.ArgumentList.Add("-c:v");
        psi.ArgumentList.Add("libx264");
        psi.ArgumentList.Add("-preset");
        psi.ArgumentList.Add("veryfast");
        psi.ArgumentList.Add("-crf");
        psi.ArgumentList.Add("20");
        psi.ArgumentList.Add("-pix_fmt");
        psi.ArgumentList.Add("yuv420p");
        psi.ArgumentList.Add("-c:a");
        psi.ArgumentList.Add("aac");
        psi.ArgumentList.Add("-b:a");
        psi.ArgumentList.Add("128k");
        psi.ArgumentList.Add("-movflags");
        psi.ArgumentList.Add("+faststart");
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("mp4");
        psi.ArgumentList.Add(clip);

        using var process = new Process { StartInfo = psi };
        if (!process.Start()) throw new IOException("Nao foi possivel iniciar FFmpeg para A-B.");
        var errors = process.StandardError.ReadToEndAsync();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            try { await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException("Tempo excedido ao preparar o recorte A-B.");
        }
        var errorText = await errors.ConfigureAwait(false);
        if (process.ExitCode != 0 || !File.Exists(clip) || new FileInfo(clip).Length == 0)
            throw new IOException("Falha no corte A-B. " + FirstMeaningfulLine(errorText));

        // Existing validated copy + receipt pipeline; no overwrite and no write to HLS.
        var hash = await ExportPreparedWindowAsync(prepared with { MediaPath = clip }, destination, cancellationToken)
            .ConfigureAwait(false);
        WritePlayerEvent("player.export.ab.verified", $"A={markA:c}; B={markB:c}; sha256={hash}");
        return hash;
    }
    finally
    {
        try { if (File.Exists(clip)) File.Delete(clip); } catch { }
    }
}

    // RC: exports only the already prepared, epoch-bounded MP4 playback window.
    // Never accepts an arbitrary recording source, playlist, or FFmpeg command.
    public async Task<string> ExportPreparedWindowAsync(
        PreparedPlayback prepared,
        string destinationPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        if (string.IsNullOrWhiteSpace(destinationPath))
            throw new ArgumentException("Escolha o caminho de destino do MP4.", nameof(destinationPath));

        var source = Path.GetFullPath(prepared.MediaPath);
        var destination = Path.GetFullPath(destinationPath);
        var cacheRoot = GetPlaybackCacheDirectory();
        if (!IsBelowDirectory(source, cacheRoot) ||
            !Path.GetExtension(source).Equals(".mp4", StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(source) || new FileInfo(source).Length == 0)
            throw new InvalidOperationException("Janela MP4 de reprodução indisponível no cache privado.");
        if (!File.Exists(prepared.Entry.ManifestPath) ||
            !(IsBelowDirectory(prepared.Entry.ManifestPath, _root) ||
              (_archiveRoot is not null && IsBelowDirectory(prepared.Entry.ManifestPath, _archiveRoot))))
            throw new InvalidOperationException("A origem da gravação não corresponde ao catálogo autorizado.");
        if (!Path.GetExtension(destination).Equals(".mp4", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("O arquivo exportado deve ter extensão .mp4.");
        if (IsBelowDirectory(destination, _root) ||
            (_archiveRoot is not null && IsBelowDirectory(destination, _archiveRoot)) ||
            IsBelowDirectory(destination, cacheRoot))
            throw new InvalidOperationException("Escolha uma pasta de exportação fora das gravações e do cache.");

        var directory = Path.GetDirectoryName(destination);
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            throw new DirectoryNotFoundException("A pasta de exportação não existe.");
        var checksumPath = destination + ".sha256";
        if (File.Exists(destination) || File.Exists(checksumPath))
            throw new IOException("O MP4 ou seu recibo já existe. Escolha outro nome.");

        var nonce = Guid.NewGuid().ToString("N");
        var partial = Path.Combine(directory, $".{Path.GetFileName(destination)}.{nonce}.partial");
        var checksumPartial = partial + ".sha256";
        try
        {
            await using (var input = new FileStream(source, FileMode.Open, FileAccess.Read,
                FileShare.Read, 1024 * 1024, useAsync: true))
            await using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 1024 * 1024, useAsync: true))
            {
                await input.CopyToAsync(output, cancellationToken);
                await output.FlushAsync(cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            string sourceHash, copiedHash;
            await using (var input = File.OpenRead(source))
                sourceHash = Convert.ToHexString(await SHA256.HashDataAsync(input, cancellationToken)).ToLowerInvariant();
            await using (var output = File.OpenRead(partial))
                copiedHash = Convert.ToHexString(await SHA256.HashDataAsync(output, cancellationToken)).ToLowerInvariant();
            if (!string.Equals(sourceHash, copiedHash, StringComparison.Ordinal))
                throw new IOException("O MP4 exportado não passou na conferência SHA-256.");

            // Canonical LF receipt, independent of Windows text newline handling.
            var receipt = Encoding.ASCII.GetBytes($"{copiedHash}  {Path.GetFileName(destination)}\n");
            await File.WriteAllBytesAsync(checksumPartial, receipt, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (File.Exists(destination) || File.Exists(checksumPath))
                throw new IOException("O destino foi ocupado durante a exportação. Escolha outro nome.");

            File.Move(partial, destination); // never overwrite
            try { File.Move(checksumPartial, checksumPath); }
            catch
            {
                try { File.Delete(destination); } catch { }
                throw;
            }
            WritePlayerEvent("player.export.verified", $"bytes={new FileInfo(destination).Length}; sha256={copiedHash}");
            return copiedHash;
        }
        finally
        {
            try { if (File.Exists(partial)) File.Delete(partial); } catch { }
            try { if (File.Exists(checksumPartial)) File.Delete(checksumPartial); } catch { }
        }
    }


    private static bool IsBelowDirectory(string candidate, string root)
    {
        var relative = Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(candidate));
        return relative != "." && relative != ".." &&
               !Path.IsPathRooted(relative) &&
               !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
               !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
    }


    private async Task<string> CreateSeekablePlaybackProxyAsync(
        DailyRecordingEntry entry,
        string snapshot,
        TimeSpan windowStart,
        TimeSpan windowLength,
        CancellationToken cancellationToken)
    {
        if (_ffmpegPath is null) throw new InvalidOperationException("FFmpeg não disponível.");


        var cacheDirectory = GetPlaybackCacheDirectory();
        Directory.CreateDirectory(cacheDirectory);


        var stamp = File.GetLastWriteTimeUtc(entry.ManifestPath).Ticks;
        var startBucket = (long)Math.Floor(windowStart.TotalSeconds);
        var lengthBucket = (long)Math.Ceiling(windowLength.TotalSeconds);
        var baseName = $"{entry.Date:yyyy-MM-dd}_{stamp}_w{startBucket:000000}_{lengthBucket:0000}";
        var output = Path.Combine(cacheDirectory, baseName + ".mp4");
        var partial = Path.Combine(cacheDirectory, baseName + ".partial.mp4");


        try { if (File.Exists(partial)) File.Delete(partial); } catch { }
        if (File.Exists(output) && new FileInfo(output).Length > 0)
        {
            try { File.SetLastWriteTimeUtc(output, DateTime.UtcNow); } catch { }
            CleanupOldPlaybackCache(cacheDirectory, GetPlaybackCacheLimitGiB());
            return output;
        }


        var psi = NewFfmpegProcess();
        foreach (var arg in new[]
        {
            "-hide_banner", "-loglevel", "warning", "-y",
            "-fflags", "+genpts+discardcorrupt",
            "-protocol_whitelist", "file,crypto,data",
            "-i", snapshot,
            "-map", "0:v:0",
            "-map", "0:a:0?",
            "-c:v", "copy",
            // Campo R016.13 em gravação capturada: o HLS pode devolver AAC
            // com PTS inicial deslocado ~10 s. Alinhar áudio por amostras
            // ao início da janela sem recodificar o vídeo.
            "-af", "asetpts=N/SR/TB",
            "-c:a", "aac",
            "-b:a", "128k",
            "-max_interleave_delta", "0",
            "-avoid_negative_ts", "make_zero",
            "-movflags", "+faststart",
            partial
        })
            psi.ArgumentList.Add(arg);


        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Não foi possível preparar a janela de reprodução indexada.");


        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(entry.IsCloudArchived ? TimeSpan.FromMinutes(5) : TimeSpan.FromMinutes(2));


        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            TryKillProcessTree(process);
            if (cancellationToken.IsCancellationRequested)
                throw new OperationCanceledException(cancellationToken);
            throw;
        }


        _ = await stdout;
        var errorText = await stderr;
        if (process.ExitCode != 0 || !File.Exists(partial) || new FileInfo(partial).Length == 0)
            throw new InvalidOperationException(
                $"Falha ao preparar janela de reprodução (FFmpeg {process.ExitCode}). {FirstMeaningfulLine(errorText)}".Trim());


        File.Move(partial, output, overwrite: true);
        return output;
    }


    private ProcessStartInfo NewFfmpegProcess()
        => new()
        {
            FileName = _ffmpegPath!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };


    private string GetPlaybackCacheDirectory()
        => _playbackCacheDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CameraGuard",
            "playback-cache");


    private int GetPlaybackCacheLimitGiB()
        => Math.Clamp(_storageSettings?.PlaybackCacheGB ?? 2, 1, 20);


    private static void CleanupOldPlaybackCache(string directory, int maxCacheGiB)
    {
        try
        {
            var now = DateTime.UtcNow;
            foreach (var path in Directory.EnumerateFiles(directory, "*.*", SearchOption.AllDirectories))
            {
                try
                {
                    var info = new FileInfo(path);
                    var partialStale = path.Contains(".partial.", StringComparison.OrdinalIgnoreCase) &&
                                       info.LastWriteTimeUtc < now.AddHours(-1);
                    if (partialStale || info.LastWriteTimeUtc < now.AddDays(-1)) info.Delete();
                }
                catch { }
            }


            // Janelas MP4 são apenas cache: mantenha no máximo três janelas recentes.
            // Arquivos muito recentes recebem uma carência para não interferir em outro
            // player que ainda possa estar consumindo a mesma janela.
            var windows = Directory.EnumerateFiles(directory, "*.mp4", SearchOption.TopDirectoryOnly)
                                   .Where(x => !x.EndsWith(".partial.mp4", StringComparison.OrdinalIgnoreCase))
                                   .Select(x => new FileInfo(x))
                                   .OrderByDescending(x => x.LastWriteTimeUtc)
                                   .ToArray();
            foreach (var stale in windows.Skip(3).Where(x => x.LastWriteTimeUtc < now.AddMinutes(-15)))
            {
                try { stale.Delete(); } catch { }
            }


            // Miniaturas são pequenas, mas o hover pode gerar muitas ao longo de dias.
            var thumbs = Directory.EnumerateFiles(directory, "*.jpg", SearchOption.AllDirectories)
                                  .Select(x => new FileInfo(x))
                                  .OrderByDescending(x => x.LastWriteTimeUtc)
                                  .ToArray();
            foreach (var stale in thumbs.Skip(200))
            {
                try { stale.Delete(); } catch { }
            }


            // O cache local é apenas uma camada de hidratação/reprodução. Em modo
            // arquivo na nuvem ele não pode crescer indefinidamente.
            var maxBytes = Math.Max(1L, maxCacheGiB) * 1024L * 1024L * 1024L;
            var cached = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                .Where(path => !path.Contains(".partial.", StringComparison.OrdinalIgnoreCase))
                .Select(path => { try { return new FileInfo(path); } catch { return null; } })
                .Where(info => info is not null && info.Exists)
                .Cast<FileInfo>()
                .OrderByDescending(info => info.LastWriteTimeUtc)
                .ToArray();
            long cacheBytes = cached.Sum(info => info.Length);
            foreach (var stale in cached.Reverse())
            {
                if (cacheBytes <= maxBytes) break;
                if (stale.LastWriteTimeUtc >= now.AddMinutes(-10)) continue;
                try
                {
                    var length = stale.Length;
                    stale.Delete();
                    cacheBytes = Math.Max(0L, cacheBytes - length);
                }
                catch { }
            }


            foreach (var child in Directory.EnumerateDirectories(directory, "*", SearchOption.AllDirectories)
                                           .OrderByDescending(x => x.Length))
            {
                try { if (!Directory.EnumerateFileSystemEntries(child).Any()) Directory.Delete(child); }
                catch { }
            }
        }
        catch { }
    }


    public void WritePlayerEvent(string code, string message)
    {
        var line = $"{DateTimeOffset.Now:O} | {code} | {message}{Environment.NewLine}";
        try
        {
            var directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CameraGuard",
                "logs");
            Directory.CreateDirectory(directory);
            File.AppendAllText(Path.Combine(directory, "player.log"), line);
        }
        catch { }


        // Se o backup aponta para uma pasta sincronizada (ex.: Google Drive Desktop),
        // espelha o log de playback para facilitar diagnóstico remoto sem depender do PC.
        try
        {
            var mirrorRoot = !string.IsNullOrWhiteSpace(_archiveRoot)
                ? _archiveRoot
                : _storageSettings?.BackupEnabled == true && !string.IsNullOrWhiteSpace(_storageSettings.BackupDirectory)
                    ? Path.Combine(_storageSettings.BackupDirectory, "CameraGuard")
                    : null;
            if (!string.IsNullOrWhiteSpace(mirrorRoot))
            {
                var mirror = Path.Combine(mirrorRoot, "Diagnostics");
                Directory.CreateDirectory(mirror);
                File.AppendAllText(Path.Combine(mirror, $"player-{DateTime.Now:yyyy-MM-dd}.log"), line);
            }
        }
        catch { }
    }


    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch { }
    }


    private void TryDeleteSnapshot(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            var fullPath = Path.GetFullPath(path);
            // The snapshot and copied media must be inside one unique cache child.
            var snapshotRoot = Path.GetFullPath(Path.Combine(GetPlaybackCacheDirectory(), "snapshots"));
            var snapshotDir = Path.GetDirectoryName(fullPath);
            if (snapshotDir is not null &&
                string.Equals(Path.GetDirectoryName(snapshotDir), snapshotRoot, StringComparison.OrdinalIgnoreCase) &&
                Path.GetFileName(snapshotDir).StartsWith("r05-", StringComparison.OrdinalIgnoreCase))
            {
                if (Directory.Exists(snapshotDir)) Directory.Delete(snapshotDir, recursive: true);
            }
            else if (string.Equals(snapshotDir, snapshotRoot, StringComparison.OrdinalIgnoreCase) &&
                     File.Exists(fullPath))
            {
                // Legacy cache snapshots are cleaned without touching source media.
                File.Delete(fullPath);
            }
        }
        catch
        {
            // Cache cleanup is best effort; never touch any recordings directory.
        }
    }


    private static string FirstMeaningfulLine(string? text)
        => string.IsNullOrWhiteSpace(text)
            ? string.Empty
            : text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                  .Select(x => x.Trim())
                  .FirstOrDefault(x => x.Length > 0) ?? string.Empty;


    private PlaybackSnapshot CreatePlaybackWindowSnapshot(
        DailyRecordingEntry entry,
        TimeSpan requestedPosition,
        TimeSpan maximumWindowLength)
    {
        var segments = ParseSegments(entry.ManifestPath);
        if (segments.Count == 0)
            throw new InvalidOperationException("Não há fragments no ponto escolhido da linha do tempo.");


        var targetIndex = -1;
        for (var i = 0; i < segments.Count; i++)
        {
            var segment = segments[i];
            if (requestedPosition >= segment.Offset &&
                requestedPosition < segment.Offset + segment.Duration)
            {
                targetIndex = i;
                break;
            }
        }
        if (targetIndex < 0)
            targetIndex = segments.Count - 1;


        // Descobre a região contínua (uma epoch/mapa). O proxy MP4 nunca cruza uma
        // #EXT-X-DISCONTINUITY: ao terminar uma região, o player carrega a próxima.
        var groupStartIndex = targetIndex;
        while (groupStartIndex > 0)
        {
            var current = segments[groupStartIndex];
            var previous = segments[groupStartIndex - 1];
            if (current.DiscontinuityBefore ||
                !string.Equals(current.MapLine, previous.MapLine, StringComparison.Ordinal))
                break;
            groupStartIndex--;
        }


        var groupEndIndex = targetIndex;
        while (groupEndIndex + 1 < segments.Count)
        {
            var next = segments[groupEndIndex + 1];
            var current = segments[groupEndIndex];
            if (next.DiscontinuityBefore ||
                !string.Equals(next.MapLine, current.MapLine, StringComparison.Ordinal))
                break;
            groupEndIndex++;
        }


        var groupStart = segments[groupStartIndex].Offset;
        var groupEnd = segments[groupEndIndex].Offset + segments[groupEndIndex].Duration;
        var relative = requestedPosition - groupStart;
        if (relative < TimeSpan.Zero) relative = TimeSpan.Zero;


        var bucketSeconds = Math.Floor(relative.TotalSeconds / maximumWindowLength.TotalSeconds) *
                            maximumWindowLength.TotalSeconds;
        var desiredStart = groupStart + TimeSpan.FromSeconds(Math.Max(0, bucketSeconds));
        var desiredEnd = desiredStart + maximumWindowLength;
        if (desiredEnd > groupEnd) desiredEnd = groupEnd;


        var selected = segments
            .Skip(groupStartIndex)
            .Take(groupEndIndex - groupStartIndex + 1)
            .Where(x => x.Offset < desiredEnd && x.Offset + x.Duration > desiredStart)
            .ToArray();
        if (selected.Length == 0)
            throw new InvalidOperationException("Não há fragments no ponto escolhido da linha do tempo.");


        var targetDuration = Math.Max(1, (int)Math.Ceiling(selected.Max(x => x.Duration.TotalSeconds)));
        var output = new List<string>
        {
            "#EXTM3U",
            "#EXT-X-VERSION:7",
            $"#EXT-X-TARGETDURATION:{targetDuration}",
            "#EXT-X-MEDIA-SEQUENCE:0",
            "#EXT-X-PLAYLIST-TYPE:VOD",
            SnapshotMapDirective(entry.DirectoryPath, selected[0].MapLine)
        };


        foreach (var segment in selected)
        {
            if (segment.ProgramTime is not null)
                output.Add($"#EXT-X-PROGRAM-DATE-TIME:{segment.ProgramTime.Value:O}");
            output.Add(segment.ExtInfLine);
            output.Add(SnapshotFileUri(entry.DirectoryPath, segment.UriLine));
        }
        output.Add("#EXT-X-ENDLIST");


        var actualStart = selected[0].Offset;
        var actualEnd = selected[^1].Offset + selected[^1].Duration;
        var actualDuration = actualEnd - actualStart;
        var snapshot = WriteIsolatedSnapshot(output, "playback");
        return new PlaybackSnapshot(snapshot, actualStart, actualDuration);
    }


    private string CreateThumbnailSnapshot(
        DailyRecordingEntry entry,
        TimeSpan position,
        out TimeSpan offsetInsideSegment)
    {
        var segments = ParseSegments(entry.ManifestPath);
        var segment = segments.FirstOrDefault(x => position >= x.Offset && position < x.Offset + x.Duration)
                      ?? segments.LastOrDefault()
                      ?? throw new InvalidOperationException("Não há fragmento disponível para miniatura.");


        offsetInsideSegment = position - segment.Offset;
        if (offsetInsideSegment < TimeSpan.Zero) offsetInsideSegment = TimeSpan.Zero;
        if (offsetInsideSegment > segment.Duration) offsetInsideSegment = segment.Duration;


        var targetDuration = Math.Max(1, (int)Math.Ceiling(segment.Duration.TotalSeconds));
        var output = new List<string>
        {
            "#EXTM3U",
            "#EXT-X-VERSION:7",
            $"#EXT-X-TARGETDURATION:{targetDuration}",
            "#EXT-X-MEDIA-SEQUENCE:0",
            "#EXT-X-PLAYLIST-TYPE:VOD",
            SnapshotMapDirective(entry.DirectoryPath, segment.MapLine)
        };
        if (segment.ProgramTime is not null)
            output.Add($"#EXT-X-PROGRAM-DATE-TIME:{segment.ProgramTime.Value:O}");
        output.Add(segment.ExtInfLine);
        output.Add(SnapshotFileUri(entry.DirectoryPath, segment.UriLine));
        output.Add("#EXT-X-ENDLIST");


        return WriteIsolatedSnapshot(output, "thumbnail");
    }


    // R05: make self-contained, file://-independent HLS snapshots in the
    // PRIVATE playback cache only. Never create playlists in recording folders.
    // Sources were validated by SnapshotFileUri before this method is called.
    private string WriteIsolatedSnapshot(IReadOnlyList<string> content, string kind)
    {
        var root = Path.Combine(GetPlaybackCacheDirectory(), "snapshots");
        Directory.CreateDirectory(root);
        var directory = Path.Combine(root, $"r05-{kind}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var snapshot = Path.Combine(directory, "playlist.m3u8");
        var draft = snapshot + ".partial";
        const long maximumStagedBytes = 512L * 1024 * 1024;
        long stagedBytes = 0;
        var index = 0;
        var output = new List<string>(content.Count);
        try
        {
            foreach (var line in content)
            {
                string? original = null;
                string? replacementLine = null;
                string extension = ".m4s";
                if (line.StartsWith("#EXT-X-MAP:", StringComparison.OrdinalIgnoreCase))
                {
                    var map = MapUri.Match(line);
                    if (!map.Success) throw new InvalidDataException("HLS sem mapa fMP4 válido.");
                    original = map.Groups["uri"].Value;
                    extension = ".mp4";
                }
                else if (line.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
                {
                    original = line;
                }

                if (original is not null)
                {
                    if (!Uri.TryCreate(original, UriKind.Absolute, out var uri) || !uri.IsFile)
                        throw new InvalidDataException("HLS contém referência de mídia não local.");
                    var source = Path.GetFullPath(uri.LocalPath);
                    var info = new FileInfo(source);
                    if (!info.Exists || info.Length <= 0)
                        throw new FileNotFoundException("Mídia HLS necessária não encontrada.", source);
                    if (info.Length > maximumStagedBytes - stagedBytes)
                        throw new InvalidDataException("Janela HLS excede 512 MiB de staging; exportação bloqueada nesta candidata.");
                    if (!string.Equals(Path.GetExtension(source), extension, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Extensão de fragmento HLS incompatível.");
                    var leaf = $"fragment-{index++:000000}{extension}";
                    var target = Path.Combine(directory, leaf);
                    File.Copy(source, target, overwrite: false);
                    File.SetLastWriteTimeUtc(target, DateTime.UtcNow);
                    if (new FileInfo(target).Length != info.Length)
                        throw new IOException("Cópia temporária HLS incompleta.");
                    stagedBytes += info.Length;
                    replacementLine = extension == ".mp4"
                        ? $"#EXT-X-MAP:URI=\"{leaf}\""
                        : leaf;
                }
                output.Add(replacementLine ?? line);
            }
            File.WriteAllLines(draft, output, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(draft, snapshot);
            return snapshot;
        }
        catch
        {
            // Only this new private directory is ever removed.
            try { Directory.Delete(directory, recursive: true); } catch { }
            throw;
        }
    }

    private static string SnapshotMapDirective(string dayDirectory, string mapLine)
    {
        var match = MapUri.Match(mapLine);
        if (!match.Success || !mapLine.StartsWith("#EXT-X-MAP:", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Manifesto HLS com mapa inválido para prévia isolada.");
        return $"#EXT-X-MAP:URI=\"{SnapshotFileUri(dayDirectory, match.Groups["uri"].Value)}\"";
    }

    private static string SnapshotFileUri(string dayDirectory, string reference)
    {
        // Reject remote protocols and paths outside the original HLS day directory.
        // This is scoped to the RC1 candidate: production service stays untouched.
        if (string.IsNullOrWhiteSpace(reference) || reference.IndexOfAny(['\r', '\n', '\"', '#', '?']) >= 0)
            throw new InvalidOperationException("Referência HLS inválida para prévia local.");
        if (Uri.TryCreate(reference, UriKind.Absolute, out var suppliedUri) && !suppliedUri.IsFile)
            throw new InvalidOperationException("A prévia somente aceita HLS em arquivos locais.");
        var directory = Path.GetFullPath(dayDirectory);
        var resolved = ResolvePlaylistPath(directory, reference)
            ?? throw new InvalidOperationException("Referência HLS não resolvida.");
        var path = Path.GetFullPath(resolved);
        if (!path.StartsWith(Path.TrimEndingDirectorySeparator(directory) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
            throw new InvalidOperationException("Referência HLS ausente ou fora da pasta diária.");
        if (path.IndexOfAny(['\r', '\n', '\"', '#', '?']) >= 0 ||
            (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("Arquivo HLS com caracteres ou link incompatíveis com o laboratório.");
        for (var parent = new DirectoryInfo(Path.GetDirectoryName(path)!); parent is not null; parent = parent.Parent)
        {
            if ((parent.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Pasta HLS com link/junction não permitido nesta candidata.");
            if (string.Equals(parent.FullName, directory, StringComparison.OrdinalIgnoreCase)) break;
        }
        // FFmpeg's file: protocol treats percent escapes literally on local paths.
        // New Uri(path) encodes whitespace; decode for the actual native filesystem name.
        var uri = Uri.UnescapeDataString(new Uri(path, UriKind.Absolute).AbsoluteUri);
        if (!uri.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Protocolo de mídia não local.");
        return uri;
    }

    private static IReadOnlyList<HlsSegment> ParseSegments(string manifestPath)
    {
        var result = new List<HlsSegment>();
        var offset = TimeSpan.Zero;
        string? mapLine = null;
        bool discontinuity = false;
        DateTimeOffset? programTime = null;
        string? extInfLine = null;
        TimeSpan? duration = null;


        foreach (var raw in File.ReadLines(manifestPath))
        {
            var line = raw.Trim();
            if (line.StartsWith("#EXT-X-MAP:", StringComparison.OrdinalIgnoreCase))
            {
                mapLine = line;
                continue;
            }
            if (line.Equals("#EXT-X-DISCONTINUITY", StringComparison.OrdinalIgnoreCase))
            {
                discontinuity = true;
                continue;
            }
            if (line.StartsWith("#EXT-X-PROGRAM-DATE-TIME:", StringComparison.OrdinalIgnoreCase))
            {
                var rawValue = line[(line.IndexOf(':') + 1)..];
                if (DateTimeOffset.TryParse(rawValue, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var time))
                    programTime = time;
                continue;
            }
            if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
            {
                if (TryParseExtInf(line, out var seconds))
                {
                    duration = TimeSpan.FromSeconds(Math.Max(0, seconds));
                    // Normaliza manifests antigos gravados sob locale pt-BR (ex.: 10,05,)
                    // para HLS válido com separador decimal ".".
                    extInfLine = FormattableString.Invariant($"#EXTINF:{seconds:0.###},");
                }
                continue;
            }
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (mapLine is null || duration is null || extInfLine is null) continue;


            result.Add(new HlsSegment(offset, duration.Value, programTime, mapLine, discontinuity, extInfLine, line));
            offset += duration.Value;
            discontinuity = false;
            programTime = null;
            extInfLine = null;
            duration = null;
        }


        return result;
    }


    private static bool TryParseExtInf(string line, out double seconds)
    {
        seconds = 0;
        if (!line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase)) return false;


        var raw = line[8..].Trim();
        var firstComma = raw.IndexOf(',');
        var value = firstComma >= 0 ? raw[..firstComma] : raw;


        // Compatibilidade com manifests produzidos anteriormente sob pt-BR:
        // "#EXTINF:10,05," era escrito com vírgula decimal e depois truncado para 10.
        // Quando há um segundo campo puramente numérico antes de outra vírgula, ele é
        // interpretado como a parte fracionária legada.
        if (firstComma >= 0 && firstComma + 1 < raw.Length)
        {
            var remainder = raw[(firstComma + 1)..];
            var secondComma = remainder.IndexOf(',');
            if (secondComma >= 0)
            {
                var fractional = remainder[..secondComma];
                if (value.All(char.IsDigit) &&
                    fractional.Length > 0 &&
                    fractional.All(char.IsDigit))
                {
                    value = value + "." + fractional;
                }
            }
        }


        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out seconds);
    }


    public void OpenDirectory(DailyRecordingEntry entry) => OpenDirectory(entry.DirectoryPath);
    public void OpenRoot() => OpenDirectory(_root);
    public void OpenArchiveRoot()
    {
        if (string.IsNullOrWhiteSpace(_archiveRoot))
        {
            OpenDirectory(_root);
            return;
        }
        OpenDirectory(_archiveRoot);
    }


    public static string? FindVlc()
    {
        var candidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "VideoLAN", "VLC", "vlc.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "VideoLAN", "VLC", "vlc.exe")
        };
        return candidates.FirstOrDefault(File.Exists);
    }


    private static string? ResolvePlaylistPath(string baseDirectory, string rawUri)
    {
        if (string.IsNullOrWhiteSpace(rawUri)) return null;
        var value = Uri.UnescapeDataString(rawUri.Trim().Trim('"')).Replace('/', Path.DirectorySeparatorChar);


        if (Uri.TryCreate(rawUri, UriKind.Absolute, out var uri) && uri.IsFile)
            return uri.LocalPath;


        if (Path.IsPathRooted(value))
            return Path.GetFullPath(value);


        return Path.GetFullPath(Path.Combine(baseDirectory, value));
    }


    private static void OpenDirectory(string path)
    {
        Directory.CreateDirectory(path);
        Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
    }


    private static DateTime ParseDate(string filename, DateTime fallback)
    {
        var match = ManifestDate.Match(filename);
        if (!match.Success) return fallback;
        if (DateTime.TryParseExact(
            $"{match.Groups["day"].Value}/{match.Groups["month"].Value}/{match.Groups["year"].Value}",
            "dd/MM/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            return parsed;
        return fallback;
    }
}