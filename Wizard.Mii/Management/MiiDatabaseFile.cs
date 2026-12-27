using System.IO.Abstractions;
using WheelWizard.Shared.IO;

namespace WheelWizard.WiiManagement.MiiManagement;

/// <summary>The storage behind one Mii database.</summary>
public interface IMiiDatabaseFile
{
    IDisposable AcquireWriteLock();

    bool Exists();

    byte[] ReadAllBytes();

    /// <summary>Replaces the whole database, creating it when missing. Must never leave it half written.</summary>
    OperationResult WriteAllBytes(byte[] contents, string errorMessage);
}

public sealed class FileMiiDatabase(IFileSystem fileSystem, string path) : IMiiDatabaseFile
{
    public IDisposable AcquireWriteLock()
    {
        var directory = fileSystem.Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            fileSystem.Directory.CreateDirectory(directory);

        // the database itself gets replaced, so hold a separate handle until the swap finishes
        return fileSystem.FileStream.New(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    public bool Exists() => fileSystem.File.Exists(path);

    public byte[] ReadAllBytes() => fileSystem.File.ReadAllBytes(path);

    public OperationResult WriteAllBytes(byte[] contents, string errorMessage) =>
        fileSystem.WriteAllBytesAtomic(path, contents, errorMessage);
}
