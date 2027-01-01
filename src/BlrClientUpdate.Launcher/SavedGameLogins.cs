using System.Text;

namespace BlrClientUpdate.Launcher;

/// <summary>
/// The saved logins of the game's login screen: <c>%LOCALAPPDATA%\BLRC\logins.dat</c>, which <c>dinput8.dll</c> reads and
/// writes (<c>login_screen.h</c>). Holds renewable login tokens, never passwords.
/// The layout is a fixed array of 8 entries, newest first: UTF-16 host (256), UTF-16 name (64), ASCII token (132).
/// </summary>
public sealed class SavedGameLogins(ProtectedFile file)
{
    public const int MaxEntries = 8;
    public const int HostChars = 256;
    public const int NameChars = 64;
    public const int TokenBytes = 132;
    public const int EntryBytes = (HostChars + NameChars) * 2 + TokenBytes;

    public static SavedGameLogins CreateDefault() => new(new ProtectedFile(ProtectedFile.SharedPath("logins.dat")));

    /// <summary>Returns the renewable login token for a server, or <see langword="null"/>.</summary>
    public string? FindToken(string host) =>
        ReadEntries().Find(entry => IsFor(entry, host)) is { } entry
            ? Encoding.ASCII.GetString(entry, (HostChars + NameChars) * 2, TokenBytes).Split('\0')[0]
            : null;

    /// <summary>Saves the login as the newest one. It replaces the login of the same host, or the oldest one.</summary>
    public void Save(string host, string name, string token)
    {
        byte[] entry = new byte[EntryBytes];
        PutText(entry, 0, HostChars * 2, Encoding.Unicode, host);
        PutText(entry, HostChars * 2, NameChars * 2, Encoding.Unicode, name);
        PutText(entry, (HostChars + NameChars) * 2, TokenBytes, Encoding.ASCII, token);
        WriteEntries([entry, .. ReadEntries().Where(old => !IsFor(old, host)).Take(MaxEntries - 1)]);
    }

    public void Remove(string host)
    {
        List<byte[]> entries = ReadEntries();
        if (entries.RemoveAll(entry => IsFor(entry, host)) > 0)
        {
            WriteEntries(entries);
        }
    }

    private List<byte[]> ReadEntries()
    {
        byte[]? data = file.Read();
        return data is { Length: MaxEntries * EntryBytes }
            ? data.Chunk(EntryBytes).TakeWhile(static entry => HostOf(entry).Length > 0).ToList()
            : [];
    }

    private void WriteEntries(IReadOnlyList<byte[]> entries)
    {
        if (entries.Count == 0)
        {
            file.Delete();
            return;
        }

        byte[] data = new byte[MaxEntries * EntryBytes];
        for (int i = 0; i < entries.Count; i++)
        {
            entries[i].CopyTo(data, i * EntryBytes);
        }

        file.Write(data);
    }

    private static bool IsFor(byte[] entry, string host) => HostOf(entry).Equals(host, StringComparison.OrdinalIgnoreCase);

    private static string HostOf(byte[] entry)
    {
        string text = Encoding.Unicode.GetString(entry, 0, HostChars * 2);
        int end = text.IndexOf('\0');
        return end < 0 ? text : text[..end];
    }

    private static void PutText(byte[] entry, int offset, int size, Encoding encoding, string text)
    {
        // The DLL needs the zero at the end.
        if (text.Length == 0 || text.Contains('\0') || encoding.GetByteCount(text) > size - encoding.GetByteCount("\0"))
        {
            throw new ArgumentException("This login does not fit in the file of saved logins.", nameof(text));
        }

        encoding.GetBytes(text, entry.AsSpan(offset, size));
    }
}
