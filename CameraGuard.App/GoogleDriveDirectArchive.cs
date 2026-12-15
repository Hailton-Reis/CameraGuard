using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace CameraGuard.App;

/// <summary>
/// Opt-in Google Drive API writer for the isolated CameraGuard lab. Never touches
/// existing HLS media, never deletes a local file, never receives a user password.
/// In the future a production writer must be separately validated and gated.
/// </summary>
internal sealed class GoogleDriveDirectArchive : IDisposable
{
    private static readonly SemaphoreSlim AccountGate = new(1, 1);
    private const string BundledClientResource = "CameraGuard.GoogleOAuthDesktop.json";
    private static readonly Lazy<(string ClientId, string ClientSecret)?> BundledClient = new(ReadBundledClient);
    private const string Scope = "https://www.googleapis.com/auth/drive.file";
    private const string TokenEndpoint = "https://oauth2.googleapis.com/token";
    private const string AuthorizationEndpoint = "https://accounts.google.com/o/oauth2/v2/auth";
    private const string DriveApi = "https://www.googleapis.com/drive/v3/files";
    private const string UploadApi = "https://www.googleapis.com/upload/drive/v3/files";
    private readonly string _root;
    private readonly string _labRoot;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(14) };
    private readonly SemaphoreSlim _sync = new(1, 1);
    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private readonly Action<string> _note;
    private string? _accessToken;
    private DateTimeOffset _accessExpiry;
    private bool _disposed;

    private string ClientPath => Path.Combine(_root, "oauth_desktop_client.json");
    private string RefreshPath => Path.Combine(_root, "refresh_token.dpapi");
    private string FolderPath => Path.Combine(_root, "app_folder.json");

    private static string ExistingClientPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CameraGuard", "GoogleDriveAPI", "oauth_desktop_client.json");
    public static bool HasBundledClient => BundledClient.Value.HasValue;
    public bool ClientConfigured => File.Exists(ClientPath) || File.Exists(ExistingClientPath) || HasBundledClient;
    public bool Authorized => File.Exists(RefreshPath);
    public string FolderDescription => "CameraGuard - Capturas API (pasta criada pelo aplicativo)";

    public GoogleDriveDirectArchive(string labRoot, Action<string> note)
    {
        _labRoot = labRoot;
        _note = note;
        _root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CameraGuard", "GoogleDriveAPI_Product");
        Directory.CreateDirectory(_root);
    }

    public void ImportDesktopClient(string path)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(GoogleDriveDirectArchive));
        if (Authorized) throw new InvalidOperationException("Desconecte a conta antes de trocar o cliente OAuth.");
        using var input = File.OpenRead(path);
        var (clientId, clientSecret) = ParseDesktopClient(input);
        File.WriteAllText(ClientPath, JsonSerializer.Serialize(new { installed = new { client_id = clientId, client_secret = clientSecret } }),
            new UTF8Encoding(false));
        _note("r13_google_desktop_oauth_configured");
    }

    private (string ClientId, string ClientSecret) ReadClient()
    {
        var path = File.Exists(ClientPath) ? ClientPath : ExistingClientPath;
        if (File.Exists(path))
        {
            using var input = File.OpenRead(path);
            return ParseDesktopClient(input);
        }

        return BundledClient.Value ??
            throw new InvalidOperationException("Esta instalação ainda não tem um cliente Google configurado.");
    }

    private static (string ClientId, string ClientSecret)? ReadBundledClient()
    {
        using var resource = typeof(GoogleDriveDirectArchive).Assembly.GetManifestResourceStream(BundledClientResource);
        return resource is null ? null : ParseDesktopClient(resource);
    }

    private static (string ClientId, string ClientSecret) ParseDesktopClient(Stream input)
    {
        using var document = JsonDocument.Parse(input);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("installed", out var installed) || installed.ValueKind != JsonValueKind.Object ||
            !installed.TryGetProperty("client_id", out var idElement) || idElement.ValueKind != JsonValueKind.String ||
            !installed.TryGetProperty("client_secret", out var secretElement) || secretElement.ValueKind != JsonValueKind.String)
            throw new InvalidDataException("A configuração do Google precisa ser de um cliente OAuth do tipo Desktop.");

        var clientId = idElement.GetString()!;
        var clientSecret = secretElement.GetString()!;
        if (!Regex.IsMatch(clientId, @"^[0-9]+-[A-Za-z0-9_-]+\.apps\.googleusercontent\.com$", RegexOptions.CultureInvariant)
            || string.IsNullOrWhiteSpace(clientSecret) || clientSecret.Length > 500)
            throw new InvalidDataException("O cliente OAuth Desktop do Google está incompleto.");

        return (clientId, clientSecret);
    }

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        await AccountGate.WaitAsync(cancellationToken);
        try
        {
            if (!Authorized) await AuthorizeAsync(cancellationToken);
        }
        finally { AccountGate.Release(); }
    }

    private async Task AuthorizeAsync(CancellationToken cancellationToken)
    {
        var (clientId, secret) = ReadClient();
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(48));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var state = Base64Url(RandomNumberGenerator.GetBytes(24));
        // Bind only to loopback. The OS allocates an ephemeral port to avoid hardcoded ports.
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        var redirect = $"http://127.0.0.1:{port}/";
        using var listener = new HttpListener();
        listener.Prefixes.Add(redirect);
        try { listener.Start(); }
        catch (HttpListenerException ex) { throw new InvalidOperationException("Não foi possível iniciar o retorno local de autorização do Google.", ex); }
        var args = new Dictionary<string, string> {
            ["client_id"] = clientId, ["redirect_uri"] = redirect,
            ["response_type"] = "code", ["scope"] = Scope,
            ["code_challenge"] = challenge, ["code_challenge_method"] = "S256",
            ["access_type"] = "offline", ["prompt"] = "select_account consent", ["state"] = state
        };
        var url = AuthorizationEndpoint + "?" + string.Join("&", args.Select(x =>
            Uri.EscapeDataString(x.Key) + "=" + Uri.EscapeDataString(x.Value)));
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        HttpListenerContext callback;
        try { callback = await listener.GetContextAsync().WaitAsync(TimeSpan.FromMinutes(3), cancellationToken); }
        catch (TimeoutException) { throw new TimeoutException("Login Google não concluído em 3 minutos."); }
        var receivedState = callback.Request.QueryString["state"];
        var code = callback.Request.QueryString["code"];
        var error = callback.Request.QueryString["error"];
        var valid = string.Equals(state, receivedState, StringComparison.Ordinal) &&
            !string.IsNullOrWhiteSpace(code) && string.IsNullOrWhiteSpace(error);
        if (!valid)
        {
            await ReplyToBrowserAsync(callback.Response, connected: false);
            throw new InvalidOperationException("Autorização recusada ou resposta OAuth inválida.");
        }

        var connected = false;
        try
        {
            using var content = new FormUrlEncodedContent(new Dictionary<string, string> {
                ["client_id"] = clientId, ["client_secret"] = secret,
                ["code"] = code!, ["code_verifier"] = verifier,
                ["grant_type"] = "authorization_code", ["redirect_uri"] = redirect
            });
            using var exchange = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            exchange.CancelAfter(TimeSpan.FromSeconds(30));
            using var response = await _http.PostAsync(TokenEndpoint, content, exchange.Token);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException("Google recusou a troca do código OAuth (HTTP " + (int)response.StatusCode + ").");
            using var tokens = JsonDocument.Parse(await response.Content.ReadAsStringAsync(exchange.Token));
            var refresh = tokens.RootElement.TryGetProperty("refresh_token", out var val) ? val.GetString() : null;
            var accessToken = tokens.RootElement.GetProperty("access_token").GetString();
            var expiry = DateTimeOffset.UtcNow.AddSeconds(tokens.RootElement.GetProperty("expires_in").GetInt32());
            if (string.IsNullOrWhiteSpace(refresh) || string.IsNullOrWhiteSpace(accessToken))
                throw new InvalidOperationException("O Google não retornou a autorização para enviar recortes. Conecte novamente.");

            cancellationToken.ThrowIfCancellationRequested();
            // A new authorization must never reuse the previous account's cached folder.
            File.Delete(FolderPath);
            SaveProtected(RefreshPath, refresh);
            _accessToken = accessToken;
            _accessExpiry = expiry;
            connected = true;
            _note("r13_google_api_oauth_connected");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("O Google demorou para concluir a autorização. Tente novamente.");
        }
        finally { await ReplyToBrowserAsync(callback.Response, connected); }
    }

    private static async Task ReplyToBrowserAsync(HttpListenerResponse response, bool connected)
    {
        var message = connected
            ? "Conta Google conectada. Volte ao CameraGuard."
            : "Não foi possível conectar a conta Google. Volte ao CameraGuard.";
        var bytes = Encoding.UTF8.GetBytes("<!doctype html><meta charset='utf-8'><title>CameraGuard</title><p>" + message + "</p>");
        try
        {
            response.ContentType = "text/html; charset=utf-8";
            response.ContentLength64 = bytes.Length;
            await response.OutputStream.WriteAsync(bytes);
        }
        catch (IOException) { }
        catch (HttpListenerException) { }
        finally { response.Close(); }
    }

    public void Disconnect()
    {
        if (!AccountGate.Wait(0))
            throw new InvalidOperationException("Aguarde a operação do Google em andamento.");
        try { ClearAuthorization(); }
        finally { AccountGate.Release(); }
    }

    private void ClearAuthorization()
    {
        // Clearing local tokens does NOT remotely revoke access. Revocation may be
        // performed on the Google Account permissions page by the account owner.
        _accessToken = null;
        _accessExpiry = default;
        // Folder IDs belong to the authorized account; never reuse across accounts.
        File.Delete(FolderPath);
        File.Delete(RefreshPath);
        _note("r13_google_api_oauth_disconnected_locally");
    }

    private async Task<string> AccessTokenAsync(CancellationToken ct)
    {
        await _tokenGate.WaitAsync(ct);
        try
        {
            if (_accessToken is not null && DateTimeOffset.UtcNow < _accessExpiry.AddMinutes(-2)) return _accessToken;
            if (!Authorized) throw new InvalidOperationException("Conecte sua conta Google antes de enviar gravações.");
            var (clientId, clientSecret) = ReadClient();
            using var content = new FormUrlEncodedContent(new Dictionary<string, string> {
                ["client_id"] = clientId, ["client_secret"] = clientSecret,
                ["refresh_token"] = ReadProtected(RefreshPath), ["grant_type"] = "refresh_token"
            });
            using var result = await _http.PostAsync(TokenEndpoint, content, ct);
            if (!result.IsSuccessStatusCode)
                throw new InvalidOperationException("A autorização Google expirou ou foi revogada (HTTP " + (int)result.StatusCode + "). Reconecte a conta.");
            using var json = JsonDocument.Parse(await result.Content.ReadAsStringAsync(ct));
            _accessToken = json.RootElement.GetProperty("access_token").GetString() ?? throw new InvalidDataException("Access token ausente.");
            _accessExpiry = DateTimeOffset.UtcNow.AddSeconds(json.RootElement.GetProperty("expires_in").GetInt32());
            return _accessToken;
        }
        finally { _tokenGate.Release(); }
    }

    private async Task<HttpRequestMessage> AuthorizedRequestAsync(HttpMethod method, string url, CancellationToken ct)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await AccessTokenAsync(ct));
        return req;
    }

    private async Task<string> EnsureFolderAsync(CancellationToken ct)
    {
        if (File.Exists(FolderPath))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(FolderPath, Encoding.UTF8));
            var value = doc.RootElement.GetProperty("id").GetString();
            if (!string.IsNullOrWhiteSpace(value) && Regex.IsMatch(value, "^[A-Za-z0-9_-]{10,120}$")) return value;
        }
        var metadata = new { name = "CameraGuard - Capturas API", mimeType = "application/vnd.google-apps.folder",
            description = "Arquivos enviados pelo CameraGuard com consentimento do usuário." };
        using var request = await AuthorizedRequestAsync(HttpMethod.Post, DriveApi + "?fields=id,name", ct);
        request.Content = new StringContent(JsonSerializer.Serialize(metadata), Encoding.UTF8, "application/json");
        using var response = await _http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException("Não foi possível criar a pasta de gravações no Drive (HTTP " + (int)response.StatusCode + ").");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var folder = json.RootElement.GetProperty("id").GetString() ?? throw new InvalidDataException("Google não retornou o ID da pasta.");
        File.WriteAllText(FolderPath, JsonSerializer.Serialize(new { id = folder }), new UTF8Encoding(false));
        return folder;
    }

    public async Task<int> UploadPendingAsync(Action<string> progress, CancellationToken ct = default)
    {
        if (!Authorized) throw new InvalidOperationException("Conecte sua conta Google antes de enviar gravações.");
        await _sync.WaitAsync(ct);
        try
        {
            var folderId = await EnsureFolderAsync(ct);
            var done = 0;
            // Only lab media with a PASS receipt are eligible, not videos from Drive.
            foreach (var reportFile in Directory.Exists(_labRoot)
                ? Directory.EnumerateFiles(_labRoot, "HARDWARE_REPORT.json", SearchOption.AllDirectories)
                    .OrderByDescending(File.GetLastWriteTimeUtc).Take(200).ToArray()
                : Array.Empty<string>())
            {
                ct.ThrowIfCancellationRequested();
                var directory = Path.GetDirectoryName(reportFile)!;
                var captureId = Path.GetFileName(directory);
                if (!Guid.TryParseExact(captureId, "N", out _)) continue;
                if (File.Exists(Path.Combine(directory, "GOOGLE_DRIVE_RECEIPT.json"))) continue;
                using var report = JsonDocument.Parse(File.ReadAllText(reportFile, Encoding.UTF8));
                if (report.RootElement.GetProperty("status").GetString() != "PASS" ||
                    !report.RootElement.TryGetProperty("mp4Sha256", out var shaElement)) continue;
                var expectedSha = shaElement.GetString() ?? "";
                if (!Regex.IsMatch(expectedSha, "^[a-fA-F0-9]{64}$")) continue;
                var video = Directory.GetFiles(directory, "*.mp4", SearchOption.TopDirectoryOnly).SingleOrDefault();
                if (video is null) continue;
                progress("Verificando SHA-256 antes do envio: " + captureId[..8]);
                string actualSha, md5;
                using (var stream = File.OpenRead(video)) actualSha = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)).ToLowerInvariant();
                if (!string.Equals(actualSha, expectedSha, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("SHA-256 local diferente do recibo. Nenhum arquivo será enviado.");
                using (var stream = File.OpenRead(video)) md5 = Convert.ToHexString(await MD5.HashDataAsync(stream, ct)).ToLowerInvariant();
                progress("Enviando vídeo de " + (new FileInfo(video).Length / 1048576.0).ToString("0.0") + " MB para o Google Drive...");
                var remoteId = await UploadVerifiedAsync(video, folderId, captureId, actualSha, md5, ct);
                var receipt = new { schema = "cameraguard.r13-rc7.google-drive-receipt.v001", status = "PASS",
                    remoteFileId = remoteId, remoteFolderId = folderId, localSha256 = actualSha,
                    remoteMd5Matched = true, uploadedUtc = DateTimeOffset.UtcNow.ToString("O"),
                    localOriginalPreserved = true };
                File.WriteAllText(Path.Combine(directory, "GOOGLE_DRIVE_RECEIPT.json"), JsonSerializer.Serialize(receipt, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
                ++done;
                _note("r13_google_api_verified_upload_pass");
                progress("Cópia verificada no Google Drive: " + captureId[..8]);
            }
            return done;
        }
        finally { _sync.Release(); }
    }

    private async Task<string> UploadVerifiedAsync(string path, string folderId, string captureId, string sha, string md5, CancellationToken ct, string? stateDirectory = null)
    {
        var length = new FileInfo(path).Length;
        var directory = Path.GetDirectoryName(path)!;
        // Search by immutable capture ID prevents duplicates after a crash just before receipt writing.
        var existing = await FindExistingAsync(folderId, captureId, ct);
        if (existing is not null)
        {
            await VerifyRemoteAsync(existing, length, md5, ct);
            return existing;
        }
        var sessionPath = Path.Combine(stateDirectory ?? directory, "GOOGLE_UPLOAD_SESSION.dpapi");
        string session;
        if (File.Exists(sessionPath))
        {
            var saved = ReadProtected(sessionPath).Split('\n');
            if (saved.Length == 3 && saved[1] == sha && saved[2] == length.ToString() && SafeSessionUrl(saved[0]))
                session = saved[0];
            else throw new InvalidDataException("Sessão retomável não corresponde à gravação local.");
        }
        else
        {
            var metadata = new { name = "CameraGuard_" + captureId + ".mp4", mimeType = "video/mp4", parents = new[] { folderId },
                appProperties = new Dictionary<string, string> { ["captureId"] = captureId, ["sourceSha256"] = sha } };
            using var req = await AuthorizedRequestAsync(HttpMethod.Post, UploadApi + "?uploadType=resumable&fields=id,name,size,md5Checksum", ct);
            req.Headers.TryAddWithoutValidation("X-Upload-Content-Type", "video/mp4");
            req.Headers.TryAddWithoutValidation("X-Upload-Content-Length", length.ToString());
            req.Content = new StringContent(JsonSerializer.Serialize(metadata), Encoding.UTF8, "application/json");
            using var res = await _http.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode) throw new InvalidOperationException("Google Drive não aceitou o início do upload (HTTP " + (int)res.StatusCode + ").");
            session = res.Headers.Location?.AbsoluteUri ?? throw new InvalidDataException("Sessão de upload não retornada pelo Google.");
            if (!SafeSessionUrl(session)) throw new InvalidDataException("URL de upload inesperada.");
            SaveProtected(sessionPath, session + "\n" + sha + "\n" + length);
        }
        var offset = 0L;
        if (File.Exists(sessionPath))
        {
            // Query byte offset (even for a new session) so a partial upload can resume.
            using var query = new HttpRequestMessage(HttpMethod.Put, session) { Content = new ByteArrayContent(Array.Empty<byte>()) };
            query.Content.Headers.TryAddWithoutValidation("Content-Range", "bytes */" + length);
            using var status = await _http.SendAsync(query, ct);
            if ((int)status.StatusCode == 308)
            {
                var range = status.Headers.TryGetValues("Range", out var values) ? values.FirstOrDefault() : null;
                if (range is not null && Regex.Match(range, @"^bytes=0-(\d+)$") is { Success: true } m)
                    offset = long.Parse(m.Groups[1].Value) + 1;
            }
            else if (status.IsSuccessStatusCode)
            {
                using var json = JsonDocument.Parse(await status.Content.ReadAsStringAsync(ct));
                var remote = json.RootElement.GetProperty("id").GetString()!;
                await VerifyRemoteAsync(remote, length, md5, ct);
                File.Delete(sessionPath);
                return remote;
            }
            else if ((int)status.StatusCode is 404 or 410)
            {
                File.Delete(sessionPath);
                throw new IOException("Sessão expirada. Tente sincronizar novamente para iniciar outra sessão.");
            }
            else throw new IOException("Não foi possível consultar o upload parcial (HTTP " + (int)status.StatusCode + ").");
        }
        if (offset >= length) throw new IOException("O Google não confirmou a finalização do arquivo.");
        using (var input = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            input.Position = offset;
            using var req = new HttpRequestMessage(HttpMethod.Put, session);
            req.Content = new StreamContent(input);
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
            req.Content.Headers.ContentLength = length - offset;
            req.Content.Headers.TryAddWithoutValidation("Content-Range", $"bytes {offset}-{length - 1}/{length}");
            using var result = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!result.IsSuccessStatusCode)
                throw new IOException("Upload ainda não concluído no Google Drive (HTTP " + (int)result.StatusCode + "). Retomar depois.");
            using var json = JsonDocument.Parse(await result.Content.ReadAsStringAsync(ct));
            var remoteId = json.RootElement.GetProperty("id").GetString() ?? throw new InvalidDataException("Google não retornou ID do arquivo enviado.");
            await VerifyRemoteAsync(remoteId, length, md5, ct);
            File.Delete(sessionPath);
            return remoteId;
        }
    }

    private async Task<string?> FindExistingAsync(string folder, string captureId, CancellationToken ct)
    {
        var q = "trashed = false and '" + folder + "' in parents and appProperties has { key='captureId' and value='" + captureId + "' }";
        using var req = await AuthorizedRequestAsync(HttpMethod.Get, DriveApi + "?fields=files(id,size,md5Checksum),nextPageToken&pageSize=20&q=" + Uri.EscapeDataString(q), ct);
        using var res = await _http.SendAsync(req, ct);
        if (!res.IsSuccessStatusCode) throw new IOException("Não foi possível verificar duplicatas no Google Drive (HTTP " + (int)res.StatusCode + ").");
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
        return doc.RootElement.GetProperty("files").EnumerateArray().Select(f => f.GetProperty("id").GetString()).FirstOrDefault();
    }

    private async Task VerifyRemoteAsync(string id, long length, string md5, CancellationToken ct)
    {
        if (!Regex.IsMatch(id, "^[A-Za-z0-9_-]{10,120}$")) throw new InvalidDataException("ID remoto inválido.");
        using var req = await AuthorizedRequestAsync(HttpMethod.Get, DriveApi + "/" + id + "?fields=id,size,md5Checksum,trashed", ct);
        using var res = await _http.SendAsync(req, ct);
        if (!res.IsSuccessStatusCode) throw new IOException("O Drive não confirmou o arquivo final (HTTP " + (int)res.StatusCode + ").");
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;
        var size = long.Parse(root.GetProperty("size").GetString()!);
        var remoteMd5 = root.GetProperty("md5Checksum").GetString() ?? "";
        if (size != length || !string.Equals(remoteMd5, md5, StringComparison.OrdinalIgnoreCase) ||
            (root.TryGetProperty("trashed", out var trashed) && trashed.GetBoolean()))
            throw new InvalidDataException("Google Drive não confirmou tamanho e MD5 da gravação. Original local preservado.");
    }

    public async Task UploadExportAsync(string path, string expectedSha, CancellationToken ct)
    {
        await AccountGate.WaitAsync(ct);
        try { await UploadExportToAuthorizedAccountAsync(path, expectedSha, ct); }
        finally { AccountGate.Release(); }
    }

    private async Task UploadExportToAuthorizedAccountAsync(string path, string expectedSha, CancellationToken ct)
    {
        if (!Authorized) throw new InvalidOperationException("Conecte a conta Google antes do envio.");
        using var input = File.OpenRead(path);
        var sha = Convert.ToHexString(await SHA256.HashDataAsync(input, ct)).ToLowerInvariant();
        if (!string.Equals(sha, expectedSha, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("O MP4 foi alterado depois da exportação.");
        input.Position = 0;
        var md5 = Convert.ToHexString(await MD5.HashDataAsync(input, ct)).ToLowerInvariant();
        var folder = await EnsureFolderAsync(ct);
        var folderKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(folder)));
        var state = Path.Combine(_root, "exports", folderKey, sha);
        Directory.CreateDirectory(state);
        var id = await UploadVerifiedAsync(path, folder, sha, sha, md5, ct, state);
        var receipt = Path.Combine(state, "GOOGLE_DRIVE_RECEIPT.json");
        var draft = receipt + "." + Guid.NewGuid().ToString("N") + ".partial";
        try
        {
            File.WriteAllText(draft, JsonSerializer.Serialize(new { status = "PASS", remoteFileId = id,
                remoteFolderId = folder, localSha256 = sha, remoteMd5Matched = true,
                localOriginalPreserved = true, uploadedUtc = DateTimeOffset.UtcNow }), new UTF8Encoding(false));
            File.Move(draft, receipt, overwrite: true);
        }
        finally { try { File.Delete(draft); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    private static bool SafeSessionUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == "https" &&
        uri.Host == "www.googleapis.com" && uri.AbsolutePath.StartsWith("/upload/drive/v3/files", StringComparison.Ordinal);

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    // Windows DPAPI keeps refresh tokens and resumable upload URLs encrypted for
    // the CURRENT Windows user, never plaintext in the project or Google Drive.
    [StructLayout(LayoutKind.Sequential)] private struct DataBlob { public int Size; public IntPtr Data; }
    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CryptProtectData(ref DataBlob input, string? description,
        IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);
    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CryptUnprotectData(ref DataBlob input, IntPtr description,
        IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);

    private static byte[] Protect(byte[] bytes, bool encrypt)
    {
        var source = new DataBlob { Size = bytes.Length, Data = Marshal.AllocHGlobal(bytes.Length) };
        try
        {
            Marshal.Copy(bytes, 0, source.Data, bytes.Length);
            DataBlob result;
            var success = encrypt
                ? CryptProtectData(ref source, "CameraGuard Google Drive API", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out result)
                : CryptUnprotectData(ref source, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out result);
            if (!success) throw new InvalidOperationException("Windows DPAPI não conseguiu proteger a autorização.");
            try
            {
                var output = new byte[result.Size];
                Marshal.Copy(result.Data, output, 0, result.Size);
                return output;
            }
            finally { LocalFree(result.Data); }
        }
        finally { Marshal.FreeHGlobal(source.Data); }
    }
    private static void SaveProtected(string path, string value) => File.WriteAllBytes(path, Protect(Encoding.UTF8.GetBytes(value), true));
    private static string ReadProtected(string path) => Encoding.UTF8.GetString(Protect(File.ReadAllBytes(path), false));

    public void Dispose()
    {
        _disposed = true;
        _http.Dispose();
        _sync.Dispose();
        _tokenGate.Dispose();
    }
}
