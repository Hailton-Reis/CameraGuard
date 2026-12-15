using System.Globalization;

namespace CameraGuard.Infrastructure.Storage;

public sealed class StorageLayout
{
    private readonly string _root;

    public StorageLayout(string root)
    {
        if (string.IsNullOrWhiteSpace(root))
            throw new ArgumentException("A pasta raiz de gravação não pode ser vazia.", nameof(root));

        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    }

    public string RootDirectory => _root;

    public string GetDayKey(DateTimeOffset localTime) => localTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public string GetDayDirectory(DateTimeOffset localTime)
    {
        var month = $"{localTime:MM}_{CultureInfo.GetCultureInfo("pt-BR").DateTimeFormat.GetMonthName(localTime.Month)}";
        return Path.Combine(_root, "Gravacoes", localTime.ToString("yyyy"), month, localTime.ToString("dd"));
    }

    public string GetDayDirectory(DateOnly day)
    {
        var monthName = CultureInfo.GetCultureInfo("pt-BR").DateTimeFormat.GetMonthName(day.Month);
        return Path.Combine(_root, "Gravacoes", day.Year.ToString("0000"), $"{day.Month:00}_{monthName}", day.Day.ToString("00"));
    }

    public string GetSessionEpochDirectory(DateTimeOffset localTime, string sessionId, int epochNumber)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            throw new ArgumentException("sessionId não pode ser vazio.", nameof(sessionId));

        var safeSession = new string(sessionId.Where(char.IsLetterOrDigit).ToArray());
        if (safeSession.Length == 0)
            throw new ArgumentException("sessionId inválido.", nameof(sessionId));

        return Path.Combine(GetDayDirectory(localTime), "epochs", $"s_{safeSession}", $"e{epochNumber:0000}");
    }

    public string GetManifestPath(DateTimeOffset localTime)
        => Path.Combine(GetDayDirectory(localTime), $"ASSISTIR_DIA_{localTime:dd-MM-yyyy}.m3u8");

    public string GetManifestPath(DateOnly day)
        => Path.Combine(GetDayDirectory(day), $"ASSISTIR_DIA_{day:dd-MM-yyyy}.m3u8");

    public void EnsureDay(DateTimeOffset localTime) => Directory.CreateDirectory(GetDayDirectory(localTime));

    public void EnsureSessionEpoch(DateTimeOffset localTime, string sessionId, int epochNumber)
        => Directory.CreateDirectory(GetSessionEpochDirectory(localTime, sessionId, epochNumber));

    public string GetRelativePath(string fullPath)
    {
        var full = Path.GetFullPath(fullPath);
        var normalizedRoot = _root + Path.DirectorySeparatorChar;
        if (!full.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(full, _root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Caminho fora da raiz do CameraGuard.");

        return Path.GetRelativePath(_root, full).Replace('\\', '/');
    }

    public string ResolveRelativePath(string relativePath)
    {
        if (Path.IsPathRooted(relativePath))
            throw new InvalidOperationException("O catálogo deve armazenar caminhos relativos à raiz.");

        var full = Path.GetFullPath(Path.Combine(_root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        var normalizedRoot = _root + Path.DirectorySeparatorChar;
        if (!full.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Caminho de catálogo fora da raiz do CameraGuard.");

        return full;
    }
}
