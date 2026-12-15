using Microsoft.Win32;

namespace CameraGuard.Infrastructure.Application;

public sealed class StartupRegistrationService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private readonly string _valueName;

    public StartupRegistrationService(string valueName = "CameraGuard") => _valueName = valueName;

    public bool IsRegistered()
    {
        if (!OperatingSystem.IsWindows()) return false;
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
        return key?.GetValue(_valueName) is string value && !string.IsNullOrWhiteSpace(value);
    }


    public bool RemoveIfMatches(string executablePath)
    {
        if (!OperatingSystem.IsWindows()) return false;
        if (string.IsNullOrWhiteSpace(executablePath))
            throw new ArgumentException("Caminho do executável inválido.", nameof(executablePath));

        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
        if (key?.GetValue(_valueName) is not string current || string.IsNullOrWhiteSpace(current))
            return false;

        var expected = $"\"{Path.GetFullPath(executablePath)}\"";
        if (!string.Equals(current.Trim(), expected, StringComparison.OrdinalIgnoreCase))
            return false;

        key.DeleteValue(_valueName, throwOnMissingValue: false);
        return true;
    }

    public void Apply(bool enabled, string executablePath)
    {
        if (!OperatingSystem.IsWindows()) return;
        if (string.IsNullOrWhiteSpace(executablePath))
            throw new ArgumentException("Caminho do executável inválido.", nameof(executablePath));

        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true)
            ?? throw new InvalidOperationException("Não foi possível abrir a chave de inicialização do Windows.");

        if (enabled)
        {
            var normalized = Path.GetFullPath(executablePath);
            key.SetValue(_valueName, $"\"{normalized}\"", RegistryValueKind.String);
        }
        else
        {
            key.DeleteValue(_valueName, throwOnMissingValue: false);
        }
    }
}
