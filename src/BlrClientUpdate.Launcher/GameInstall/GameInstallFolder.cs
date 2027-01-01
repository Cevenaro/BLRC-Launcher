using System.Globalization;
using System.IO;
using BlrClientUpdate.Protocol;

namespace BlrClientUpdate.Launcher;

public enum GameFolderState
{
    /// <summary>The folder is empty or does not exist, so the game can be installed there.</summary>
    Empty,

    /// <summary>An install or repair was paused or interrupted there.</summary>
    Unfinished,

    /// <summary>The folder holds the game, so it can be checked and repaired.</summary>
    Game,

    /// <summary>The folder holds something else. The installer does not touch it.</summary>
    Other
}

/// <summary>
/// The installer's own folder inside the game folder. It holds unfinished downloads and a log of files that are already
/// checked, so a resumed install neither downloads nor hashes them again.
/// </summary>
public sealed class GameInstallFolder
{
    private readonly object _gate = new();
    private readonly string _state;
    private readonly string _doneFile;
    private readonly string _newInstallFile;

    public GameInstallFolder(string root)
    {
        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        _state = Path.Combine(Root, GameInstallRules.StateFolder);
        _doneFile = Path.Combine(_state, "done.txt");
        _newInstallFile = Path.Combine(_state, "new-install");
    }

    public string Root { get; }

    /// <summary>Whether everything in the folder came from this installer, because the folder was empty when it started.</summary>
    public bool IsNewInstall => File.Exists(_newInstallFile);

    public static GameFolderState Examine(string root)
    {
        var folder = new GameInstallFolder(root);
        if (Path.GetPathRoot(folder.Root) == folder.Root || File.Exists(folder.Root))
        {
            return GameFolderState.Other;
        }

        if (!Directory.Exists(folder.Root) || !Directory.EnumerateFileSystemEntries(folder.Root).Any())
        {
            return GameFolderState.Empty;
        }

        if (Directory.Exists(folder._state))
        {
            return GameFolderState.Unfinished;
        }

        // The exe alone is not required: an antivirus can remove it, and a repair brings it back.
        return File.Exists(StockExeVerifier.GetExpectedExePath(folder.Root)) || Directory.Exists(Path.Combine(folder.Root, "FoxGame", "CookedPCConsole"))
            ? GameFolderState.Game
            : GameFolderState.Other;
    }

    public void Begin()
    {
        GameFolderState state = Examine(Root);
        if (state == GameFolderState.Other)
        {
            throw new ClientUpdateException($"'{Root}' already holds other files. Choose an empty folder.");
        }

        Directory.CreateDirectory(_state);
        if (state == GameFolderState.Empty)
        {
            File.WriteAllText(_newInstallFile, string.Empty);
        }
    }

    /// <summary>The unfinished download of one file. The name changes when the file or its source changes.</summary>
    public string GetPartPath(GameFileEntry file)
        => Path.Combine(_state, Sha256Helper.ComputeUtf8Hex($"{file.Path}|{file.Sha256}|{file.Source}|{file.Offset}|{file.PackedSize}") + ".part");

    public long GetPartLength(GameFileEntry file) => new FileInfo(GetPartPath(file)) is { Exists: true } part ? Math.Min(part.Length, file.PackedSize) : 0;

    public void MarkDone(GameFileEntry file, string fullPath)
    {
        string line = Describe(file, new FileInfo(fullPath)) + "\n";
        lock (_gate)
        {
            File.AppendAllText(_doneFile, line);
        }
    }

    /// <summary>Returns a check for "this file was already verified and has not been changed since".</summary>
    public Func<GameFileEntry, FileInfo, bool> ReadDone()
    {
        HashSet<string> done = File.Exists(_doneFile) ? [.. File.ReadAllLines(_doneFile)] : [];
        return (file, info) => done.Contains(Describe(file, info));
    }

    /// <summary>Removes the installer's own files. Anything else in its folder stays.</summary>
    public void Finish()
    {
        if (!Directory.Exists(_state))
        {
            return;
        }

        foreach (string file in Directory.EnumerateFiles(_state, "*.part").Concat(Directory.EnumerateFiles(_state, "*.unpacked")).ToList())
        {
            File.Delete(file);
        }

        File.Delete(_doneFile);
        File.Delete(_newInstallFile);
        if (!Directory.EnumerateFileSystemEntries(_state).Any())
        {
            Directory.Delete(_state);
        }
    }

    private static string Describe(GameFileEntry file, FileInfo info)
        => string.Create(CultureInfo.InvariantCulture, $"{file.Sha256}\t{info.Length}\t{info.LastWriteTimeUtc.Ticks}\t{file.Path}");
}
