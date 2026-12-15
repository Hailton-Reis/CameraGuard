using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CameraGuard.Infrastructure.Diagnostics;

namespace CameraGuard.Infrastructure.Updates;

public enum UpdateCheckStatus
{
    NotConfigured,
    Misconfigured,
    Current,
    UpdateAvailable,
    ChannelOlder,
    ManualUpgradeRequired
}

public sealed record UpdateRollbackPolicy(
    string Policy = "retain-previous-package",
    int MaxCachedPackages = 2,
    int HealthGraceMinutes = 10);

public sealed record UpdateRelease(
    string Version,
    string TagName,
    string PublishedAtUtc,
    string PackageUrl,
    string PackageSha256,
    long PackageBytes,
    string? ReleaseNotesUrl,
    UpdateRollbackPolicy Rollback);

public sealed record UpdateCheckResult(
    UpdateCheckStatus Status,
    string Message,
    bool IntegrityAvailable,
    UpdateRelease? Release = null);

public sealed record StagedUpdateResult(
    string PackagePath,
    string StatePath,
    long Bytes,
    string Sha256,
    string TagName,
    string Version,
    string RollbackPolicy,
    int MaxCachedPackages,
    bool AutomaticInstallationEnabled);

/// <summary>
/// Atualizador simples baseado em GitHub Releases.
/// Consulta a release pública mais recente, compara a versão, localiza o Setup oficial,
/// exige o digest SHA-256 fornecido pelo próprio GitHub para o asset e só baixa/instala
/// após ação explícita do usuário. O GitHub é a única fonte remota de versão e pacote.
/// </summary>
public sealed class UpdateChannelService : IDisposable
{
    public const bool AutomaticInstallationEnabled = true;
    public const string Repository = "Hailton-Reis/CameraGuard";
    private const string GitHubLatestReleaseApi = "https://api.github.com/repos/Hailton-Reis/CameraGuard/releases/latest";
    private const int MaxReleaseMetadataBytes = 512 * 1024;

    public static string DefaultGitHubReleaseApi => GitHubLatestReleaseApi;

    private readonly string _currentVersion;
    private readonly string _currentPatch;
    private readonly string _diagnosticsDirectory;
    private readonly string _updatesDirectory;
    private readonly IAppLogger _log;
    private readonly HttpClient _http;
    private bool _disposed;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public UpdateChannelService(
        string appData,
        string currentVersion,
        string currentPatch,
        IAppLogger log,
        HttpMessageHandler? handler = null)
    {
        _currentVersion = currentVersion;
        _currentPatch = currentPatch;
        _log = log;
        _diagnosticsDirectory = Path.Combine(appData, "diagnostics");
        _updatesDirectory = Path.Combine(appData, "updates");

        Directory.CreateDirectory(_diagnosticsDirectory);
        Directory.CreateDirectory(_updatesDirectory);

        _http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: true);
        _http.Timeout = TimeSpan.FromSeconds(30);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"CameraGuard/{currentVersion} ({currentPatch})");
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
    }

    public async Task<UpdateCheckResult> CheckAsync(CancellationToken ct = default)
    {
        try
        {
            using var response = await _http.GetAsync(GitHubLatestReleaseApi, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return await CompleteCheckAsync(
                    new UpdateCheckResult(
                        UpdateCheckStatus.NotConfigured,
                        "Ainda não há uma Release pública do CameraGuard no GitHub.",
                        false),
                    ct).ConfigureAwait(false);
            }

            response.EnsureSuccessStatusCode();
            var json = await ReadLimitedUtf8Async(response, MaxReleaseMetadataBytes, ct).ConfigureAwait(false);
            var github = JsonSerializer.Deserialize<GitHubRelease>(json, JsonOptions)
                         ?? throw new InvalidDataException("A resposta da Release do GitHub veio vazia.");

            var release = ConvertRelease(github);
            var current = ParseVersion(_currentVersion, "versão atual");
            var remote = ParseVersion(release.Version, "versão da Release");
            UpdateCheckResult result;

            if (remote > current)
            {
                result = new(
                    UpdateCheckStatus.UpdateAvailable,
                    $"Nova versão disponível no GitHub: {release.Version} ({release.TagName}).",
                    true,
                    release);
            }
            else if (remote == current)
            {
                result = new(
                    UpdateCheckStatus.Current,
                    $"Você já está usando a versão mais recente publicada no GitHub: {_currentVersion}.",
                    true,
                    release);
            }
            else
            {
                result = new(
                    UpdateCheckStatus.ChannelOlder,
                    $"Esta build ({_currentVersion}) é mais nova que a última Release pública ({release.Version}).",
                    true,
                    release);
            }

            return await CompleteCheckAsync(result, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            await _log.ErrorAsync(
                "update.github.check.failed",
                "Falha ao consultar a última Release pública no GitHub.",
                ex,
                new { repository = Repository, api = GitHubLatestReleaseApi },
                CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    public async Task<StagedUpdateResult> StageAsync(UpdateRelease release, CancellationToken ct = default)
    {
        ValidateRelease(release);
        if (ParseVersion(release.Version, "versão da Release") <= ParseVersion(_currentVersion, "versão atual"))
            throw new InvalidOperationException("Somente uma versão mais nova pode ser preparada.");

        var packageUri = ValidateGitHubPackageUrl(release.PackageUrl);
        var packageDirectory = Path.Combine(_updatesDirectory, "packages");
        Directory.CreateDirectory(packageDirectory);

        var safeVersion = Regex.Replace(release.Version, @"[^A-Za-z0-9._-]", "_");
        var finalPath = Path.Combine(packageDirectory, $"CameraGuard-Setup-{safeVersion}-win-x64.exe");
        var partialPath = finalPath + "." + Guid.NewGuid().ToString("N") + ".partial";

        if (File.Exists(finalPath))
        {
            var existing = await ComputeFileAsync(finalPath, ct).ConfigureAwait(false);
            if (existing.Bytes == release.PackageBytes &&
                string.Equals(existing.Sha256, release.PackageSha256, StringComparison.OrdinalIgnoreCase))
            {
                return await WriteStagedStateAsync(release, finalPath, existing.Bytes, existing.Sha256, ct)
                    .ConfigureAwait(false);
            }
            File.Delete(finalPath);
        }

        try
        {
            using var response = await _http.GetAsync(packageUri, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            if (response.Content.Headers.ContentLength is long declared && declared != release.PackageBytes)
                throw new InvalidDataException(
                    $"Tamanho HTTP divergente. GitHub={release.PackageBytes}, servidor={declared}.");

            await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[1024 * 1024];
            long total = 0;
            await using (var destination = new FileStream(
                partialPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                1024 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                while (true)
                {
                    var read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                    if (read == 0) break;
                    total += read;
                    if (total > release.PackageBytes)
                        throw new InvalidDataException("O download excedeu o tamanho informado pelo GitHub.");
                    hash.AppendData(buffer, 0, read);
                    await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                }

                await destination.FlushAsync(ct).ConfigureAwait(false);
                destination.Flush(flushToDisk: true);
            }

            if (total != release.PackageBytes)
                throw new InvalidDataException(
                    $"Download incompleto. Esperado={release.PackageBytes}, recebido={total}.");

            var sha256 = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            if (!string.Equals(sha256, release.PackageSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("SHA-256 do Setup não confere com o digest publicado pelo GitHub.");

            File.Move(partialPath, finalPath, overwrite: true);
            var staged = await WriteStagedStateAsync(release, finalPath, total, sha256, ct).ConfigureAwait(false);
            PrunePackageCache(packageDirectory, release.Rollback.MaxCachedPackages, finalPath);

            await _log.InfoAsync(
                "update.github.package.staged",
                $"Setup {release.Version} ({release.TagName}) baixado do GitHub e validado por tamanho + SHA-256.",
                new
                {
                    release.Version,
                    release.TagName,
                    bytes = total,
                    sha256,
                    source = "GitHub Releases",
                    rollback = release.Rollback,
                    automaticInstallationEnabled = AutomaticInstallationEnabled
                },
                ct).ConfigureAwait(false);

            return staged;
        }
        catch
        {
            TryDelete(partialPath);
            throw;
        }
    }

    public async Task PrepareInstallationAsync(StagedUpdateResult staged, int parentPid, CancellationToken ct = default)
    {
        if (!AutomaticInstallationEnabled)
            throw new InvalidOperationException("Aplicação de atualização está desativada nesta build.");
        if (parentPid <= 0)
            throw new ArgumentOutOfRangeException(nameof(parentPid));
        if (string.IsNullOrWhiteSpace(staged.PackagePath) || !File.Exists(staged.PackagePath))
            throw new FileNotFoundException("Instalador preparado não foi encontrado.", staged.PackagePath);
        if (!staged.PackagePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("O pacote preparado não é um Setup.exe válido.");

        var verified = await ComputeFileAsync(staged.PackagePath, ct).ConfigureAwait(false);
        if (verified.Bytes != staged.Bytes ||
            !string.Equals(verified.Sha256, staged.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("O instalador preparado mudou desde a validação; verifique a atualização novamente.");

        var packageDirectory = Path.GetDirectoryName(staged.PackagePath)!;
        var previousInstaller = Directory.EnumerateFiles(
                packageDirectory,
                "CameraGuard-Setup-*-win-x64.exe",
                SearchOption.TopDirectoryOnly)
            .Where(path => !string.Equals(path, staged.PackagePath, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();

        var helperPath = Path.Combine(_updatesDirectory, "apply-update.ps1");
        var applyLogPath = Path.Combine(_updatesDirectory, "apply-update.log");
        var restartPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs",
            "CameraGuard",
            "CameraGuard.exe");

        var helper = BuildInstallerHelperScript();
        await File.WriteAllTextAsync(helperPath, helper, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), ct)
            .ConfigureAwait(false);

        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-File");
        psi.ArgumentList.Add(helperPath);
        psi.ArgumentList.Add("-ParentPid");
        psi.ArgumentList.Add(parentPid.ToString(CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("-InstallerPath");
        psi.ArgumentList.Add(staged.PackagePath);
        psi.ArgumentList.Add("-RestartPath");
        psi.ArgumentList.Add(restartPath);
        psi.ArgumentList.Add("-LogPath");
        psi.ArgumentList.Add(applyLogPath);
        if (!string.IsNullOrWhiteSpace(previousInstaller))
        {
            psi.ArgumentList.Add("-PreviousInstallerPath");
            psi.ArgumentList.Add(previousInstaller);
        }

        var helperProcess = Process.Start(psi)
            ?? throw new InvalidOperationException("Não foi possível iniciar o helper de atualização.");
        helperProcess.Dispose();

        await _log.InfoAsync(
            "update.github.install.prepared",
            $"Instalação de {staged.Version} ({staged.TagName}) preparada para iniciar após o encerramento do CameraGuard.",
            new
            {
                staged.Version,
                staged.TagName,
                staged.PackagePath,
                parentPid,
                helperPath,
                previousInstaller
            },
            ct).ConfigureAwait(false);
    }

    private static string BuildInstallerHelperScript() => """
param(
    [Parameter(Mandatory=$true)][int]$ParentPid,
    [Parameter(Mandatory=$true)][string]$InstallerPath,
    [Parameter(Mandatory=$true)][string]$RestartPath,
    [Parameter(Mandatory=$true)][string]$LogPath,
    [string]$PreviousInstallerPath = ''
)
$ErrorActionPreference = 'Stop'
$installStarted = $false
function Write-UpdateLog([string]$Message) {
    $line = ('{0:o} {1}' -f [DateTimeOffset]::UtcNow, $Message)
    Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8
}
try {
    Write-UpdateLog "Aguardando CameraGuard PID $ParentPid encerrar."
    try { Wait-Process -Id $ParentPid -Timeout 180 -ErrorAction SilentlyContinue } catch { }
    if (Get-Process -Id $ParentPid -ErrorAction SilentlyContinue) {
        throw "CameraGuard não encerrou dentro de 180 s; atualização cancelada sem substituir arquivos."
    }
    if (-not (Test-Path -LiteralPath $InstallerPath -PathType Leaf)) {
        throw "Instalador preparado não existe: $InstallerPath"
    }

    $arguments = @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART','/SP-')
    Write-UpdateLog "Executando instalador validado: $InstallerPath"
    $installStarted = $true
    $setup = Start-Process -FilePath $InstallerPath -ArgumentList $arguments -Wait -PassThru
    if ($setup.ExitCode -ne 0) {
        throw "Instalador retornou exit code $($setup.ExitCode)."
    }

    Write-UpdateLog 'Instalação concluída.'
    if (Test-Path -LiteralPath $RestartPath -PathType Leaf) {
        Start-Process -FilePath $RestartPath | Out-Null
        Write-UpdateLog "CameraGuard reiniciado: $RestartPath"
    } else {
        Write-UpdateLog "Instalação concluída, mas executável de reinício não foi localizado: $RestartPath"
    }
}
catch {
    Write-UpdateLog ("FALHA: " + $_.Exception.Message)
    if ($installStarted -and $PreviousInstallerPath -and (Test-Path -LiteralPath $PreviousInstallerPath -PathType Leaf)) {
        try {
            Write-UpdateLog "Tentando rollback com instalador anterior: $PreviousInstallerPath"
            $rollback = Start-Process -FilePath $PreviousInstallerPath -ArgumentList @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART','/SP-') -Wait -PassThru
            Write-UpdateLog "Rollback terminou com exit code $($rollback.ExitCode)."
            if ($rollback.ExitCode -eq 0 -and (Test-Path -LiteralPath $RestartPath -PathType Leaf)) {
                Start-Process -FilePath $RestartPath | Out-Null
                Write-UpdateLog 'CameraGuard reiniciado após rollback.'
            }
        } catch {
            Write-UpdateLog ("ROLLBACK FALHOU: " + $_.Exception.Message)
        }
    }
    exit 1
}
finally {
    Start-Sleep -Seconds 2
    Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue
}
""";

    private async Task<UpdateCheckResult> CompleteCheckAsync(UpdateCheckResult result, CancellationToken ct)
    {
        var reportPath = Path.Combine(_diagnosticsDirectory, "update-channel-latest.json");
        var report = new
        {
            generatedAtUtc = DateTimeOffset.UtcNow,
            currentPatch = _currentPatch,
            currentVersion = _currentVersion,
            source = "GitHub Releases API",
            repository = Repository,
            api = GitHubLatestReleaseApi,
            status = result.Status.ToString(),
            result.Message,
            result.IntegrityAvailable,
            remoteVersion = result.Release?.Version,
            remoteTag = result.Release?.TagName,
            remoteDigestSha256 = result.Release?.PackageSha256,
            releaseNotesUrl = result.Release?.ReleaseNotesUrl,
            automaticInstallationEnabled = AutomaticInstallationEnabled
        };

        await WriteJsonAtomicAsync(reportPath, report, ct).ConfigureAwait(false);
        await _log.InfoAsync(
            "update.github.checked",
            result.Message,
            new
            {
                status = result.Status.ToString(),
                result.IntegrityAvailable,
                remoteVersion = result.Release?.Version,
                remoteTag = result.Release?.TagName,
                repository = Repository
            },
            ct).ConfigureAwait(false);

        return result;
    }

    private async Task<StagedUpdateResult> WriteStagedStateAsync(
        UpdateRelease release,
        string packagePath,
        long bytes,
        string sha256,
        CancellationToken ct)
    {
        var statePath = Path.Combine(_updatesDirectory, "staged-update.json");
        var staged = new StagedUpdateResult(
            packagePath,
            statePath,
            bytes,
            sha256,
            release.TagName,
            release.Version,
            release.Rollback.Policy,
            release.Rollback.MaxCachedPackages,
            AutomaticInstallationEnabled);

        var serializable = new
        {
            generatedAtUtc = DateTimeOffset.UtcNow,
            currentVersion = _currentVersion,
            currentPatch = _currentPatch,
            staged.Version,
            staged.TagName,
            staged.Bytes,
            staged.Sha256,
            packagePath = staged.PackagePath,
            source = "GitHub Releases",
            integrity = "asset digest SHA-256 + tamanho informado pelo GitHub",
            release.PublishedAtUtc,
            release.ReleaseNotesUrl,
            rollback = release.Rollback,
            automaticInstallationEnabled = AutomaticInstallationEnabled,
            note = "Setup baixado do asset oficial da Release e validado antes da instalação."
        };

        await WriteJsonAtomicAsync(statePath, serializable, ct).ConfigureAwait(false);
        return staged;
    }

    private static UpdateRelease ConvertRelease(GitHubRelease github)
    {
        if (github.Draft)
            throw new InvalidDataException("A Release retornada pelo GitHub ainda está em rascunho.");
        if (github.Prerelease)
            throw new InvalidDataException("A Release mais recente é prerelease e não será oferecida no canal estável.");

        var version = NormalizeTagVersion(github.TagName);
        _ = ParseVersion(version, "tag da Release");
        var expectedAssetName = $"CameraGuard-Setup-{version}-win-x64.exe";
        var matching = (github.Assets ?? Array.Empty<GitHubAsset>())
            .Where(a => string.Equals(a.Name, expectedAssetName, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (matching.Length == 0)
            throw new InvalidDataException($"A Release {github.TagName} não contém o asset esperado: {expectedAssetName}.");
        if (matching.Length > 1)
            throw new InvalidDataException($"A Release {github.TagName} contém mais de um asset com o nome {expectedAssetName}.");

        var asset = matching[0];
        if (asset.Size <= 0)
            throw new InvalidDataException("O Setup publicado no GitHub possui tamanho inválido.");
        var digest = ParseGitHubSha256(asset.Digest);
        _ = ValidateGitHubPackageUrl(asset.BrowserDownloadUrl);

        if (!TryCreateHttpsUri(github.HtmlUrl, out _, out var notesError))
            throw new InvalidDataException(notesError);
        if (!Uri.TryCreate(github.HtmlUrl, UriKind.Absolute, out var notesUri) ||
            !string.Equals(notesUri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("A URL da Release deve pertencer ao github.com.");

        var published = DateTimeOffset.TryParse(
            github.PublishedAt,
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind,
            out var publishedAt)
            ? publishedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)
            : DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);

        return new UpdateRelease(
            version,
            github.TagName,
            published,
            asset.BrowserDownloadUrl,
            digest,
            asset.Size,
            github.HtmlUrl,
            new UpdateRollbackPolicy());
    }

    private static void ValidateRelease(UpdateRelease release)
    {
        _ = ParseVersion(release.Version, "versão da Release");
        if (string.IsNullOrWhiteSpace(release.TagName))
            throw new InvalidDataException("Tag da Release ausente.");
        if (release.PackageBytes <= 0)
            throw new InvalidDataException("Tamanho do Setup inválido.");
        if (!Regex.IsMatch(release.PackageSha256 ?? string.Empty, @"^[a-fA-F0-9]{64}$"))
            throw new InvalidDataException("Digest SHA-256 do asset ausente ou inválido.");
        _ = ValidateGitHubPackageUrl(release.PackageUrl);
        if (release.Rollback.MaxCachedPackages is < 2 or > 5)
            throw new InvalidDataException("MaxCachedPackages fora da faixa permitida.");
    }

    private static Uri ValidateGitHubPackageUrl(string value)
    {
        if (!TryCreateHttpsUri(value, out var uri, out var error))
            throw new InvalidDataException(error);
        if (!string.Equals(uri!.Host, "github.com", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("O Setup deve ser baixado diretamente de github.com.");
        var expectedPrefix = $"/{Repository}/releases/download/";
        if (!uri.AbsolutePath.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase) ||
            !uri.AbsolutePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("A URL do Setup não corresponde a um asset de Release do repositório oficial.");
        return uri;
    }

    private static string ParseGitHubSha256(string? digest)
    {
        if (string.IsNullOrWhiteSpace(digest) || !digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("O GitHub não informou digest SHA-256 para o Setup desta Release.");
        var value = digest[7..].Trim();
        if (!Regex.IsMatch(value, @"^[a-fA-F0-9]{64}$"))
            throw new InvalidDataException("Digest SHA-256 do asset retornado pelo GitHub é inválido.");
        return value.ToLowerInvariant();
    }

    private static string NormalizeTagVersion(string tagName)
    {
        if (string.IsNullOrWhiteSpace(tagName))
            throw new InvalidDataException("Tag da Release ausente.");
        var value = tagName.Trim();
        if (value.StartsWith('v') || value.StartsWith('V')) value = value[1..];
        return value;
    }

    private static async Task<string> ReadLimitedUtf8Async(HttpResponseMessage response, int maxBytes, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength is long length && length > maxBytes)
            throw new InvalidDataException("Metadados da Release excedem o limite esperado.");

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var memory = new MemoryStream();
        var buffer = new byte[16 * 1024];
        var total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
            if (total > maxBytes)
                throw new InvalidDataException("Metadados da Release excedem o limite esperado.");
            await memory.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
        }
        return Encoding.UTF8.GetString(memory.ToArray());
    }

    private static bool TryCreateHttpsUri(string? value, out Uri? uri, out string error)
    {
        uri = null;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var parsed))
        {
            error = "URL de atualização inválida.";
            return false;
        }
        if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            error = "Atualizações remotas exigem HTTPS.";
            return false;
        }
        if (!string.IsNullOrEmpty(parsed.UserInfo))
        {
            error = "URLs de atualização não podem conter credenciais embutidas.";
            return false;
        }
        uri = parsed;
        error = string.Empty;
        return true;
    }

    private static Version ParseVersion(string value, string field)
    {
        var normalized = value.Split('-', '+')[0];
        if (!Version.TryParse(normalized, out var version))
            throw new InvalidDataException($"{field} inválido: {value}");
        return version;
    }

    private static async Task<(long Bytes, string Sha256)> ComputeFileAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            1024 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1024 * 1024];
        long total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
            hash.AppendData(buffer, 0, read);
        }
        return (total, Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant());
    }

    private static void PrunePackageCache(string directory, int keep, string currentPackage)
    {
        var packages = Directory.EnumerateFiles(directory, "CameraGuard-Setup-*-win-x64.exe", SearchOption.TopDirectoryOnly)
            .Where(path => !string.Equals(path, currentPackage, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .ToList();
        foreach (var path in packages.Skip(Math.Max(1, keep - 1))) TryDelete(path);
    }

    private static async Task WriteJsonAtomicAsync(string path, object value, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192, FileOptions.Asynchronous))
            {
                await JsonSerializer.SerializeAsync(stream, value, JsonOptions, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
            }
            File.Move(tmp, path, overwrite: true);
        }
        finally { TryDelete(tmp); }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _http.Dispose();
    }

    private sealed record GitHubRelease(
        [property: JsonPropertyName("tag_name")] string TagName,
        [property: JsonPropertyName("html_url")] string HtmlUrl,
        [property: JsonPropertyName("published_at")] string? PublishedAt,
        [property: JsonPropertyName("draft")] bool Draft,
        [property: JsonPropertyName("prerelease")] bool Prerelease,
        [property: JsonPropertyName("assets")] GitHubAsset[] Assets);

    private sealed record GitHubAsset(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("browser_download_url")] string BrowserDownloadUrl,
        [property: JsonPropertyName("size")] long Size,
        [property: JsonPropertyName("digest")] string? Digest);
}
