using System.IO;
using System.Security.Cryptography;

namespace BlrClientUpdate.Launcher;

/// <summary>A small file that only this Windows user can decrypt (DPAPI).</summary>
public sealed class ProtectedFile
{
    private readonly string _path;
    private readonly Func<byte[], byte[]> _protect;
    private readonly Func<byte[], byte[]> _unprotect;

    /// <param name="path">Full path of the file.</param>
    /// <param name="protect">Replaces DPAPI in tests.</param>
    /// <param name="unprotect">Replaces DPAPI in tests.</param>
    public ProtectedFile(string path, Func<byte[], byte[]>? protect = null, Func<byte[], byte[]>? unprotect = null)
    {
        _path = Path.GetFullPath(path);
        _protect = protect ?? (static data => ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser));
        _unprotect = unprotect ?? (static data => ProtectedData.Unprotect(data, null, DataProtectionScope.CurrentUser));
    }

    /// <summary>Full path of a file in the folder that the launcher and <c>dinput8.dll</c> share.</summary>
    public static string SharedPath(string fileName) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BLRC", fileName);

    /// <summary>Returns the content, or <see langword="null"/> when there is no file or it can't be decrypted.</summary>
    public byte[]? Read()
    {
        try
        {
            return _unprotect(File.ReadAllBytes(_path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            return null;
        }
    }

    public void Write(byte[] content)
    {
        byte[] sealedContent = _protect(content);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        string newPath = Path.ChangeExtension(_path, ".new");
        File.WriteAllBytes(newPath, sealedContent);
        File.Move(newPath, _path, overwrite: true);
    }

    public void Delete()
    {
        if (File.Exists(_path))
        {
            File.Delete(_path);
        }
    }
}
