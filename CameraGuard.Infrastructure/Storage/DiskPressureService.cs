namespace CameraGuard.Infrastructure.Storage;

public sealed record DiskSpaceSnapshot(long FreeBytes, long TotalBytes)
{
    public double FreeGiB => FreeBytes / 1024d / 1024d / 1024d;
}

public sealed class DiskPressureService
{
    public DiskSpaceSnapshot ReadForPath(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full) ?? throw new InvalidOperationException("Não foi possível determinar o volume.");
        var drive = new DriveInfo(root);
        return new DiskSpaceSnapshot(drive.AvailableFreeSpace, drive.TotalSize);
    }

    public bool IsBelowMinimum(string path, int minimumFreeSpaceGiB)
        => ReadForPath(path).FreeGiB < minimumFreeSpaceGiB;
}
