using System.Diagnostics;
using Microsoft.Data.Sqlite;

namespace CameraGuard.App;

internal static class InstalledPackageCheck
{
    public static int Run()
    {
        try
        {
            using var database = new SqliteConnection("Data Source=:memory:");
            database.Open();
            using var command = database.CreateCommand();
            command.CommandText = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "schema_R008.sql"));
            command.ExecuteNonQuery();
            command.CommandText = "SELECT count(*) FROM sqlite_master WHERE type = 'table'";
            if (Convert.ToInt64(command.ExecuteScalar()) == 0)
                return 71;

            var executable = Path.Combine(AppContext.BaseDirectory, "ffmpeg", "ffmpeg.exe");
            using var process = Process.Start(new ProcessStartInfo(executable, "-version")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            });
            if (process is null)
                return 72;
            if (!process.WaitForExit(10_000))
            {
                process.Kill(entireProcessTree: true);
                return 73;
            }
            return process.ExitCode == 0 ? 0 : 74;
        }
        catch
        {
            return 75;
        }
    }
}
