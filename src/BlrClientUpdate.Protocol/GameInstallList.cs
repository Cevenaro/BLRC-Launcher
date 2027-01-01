using System.Text.Json;

namespace BlrClientUpdate.Protocol;

/// <summary>
/// One file of the full game. <paramref name="Source"/> names the hosted object that holds its bytes, relative to the
/// download address. The bytes start at <paramref name="Offset"/> and are <paramref name="PackedSize"/> long, so many
/// files can share one hosted <c>.zip</c> and each of them can still be downloaded, resumed and repaired on its own.
/// </summary>
public sealed record GameFileEntry(
    string Path,
    long Size,
    string Sha256,
    string InstallMode,
    string Source,
    long Offset,
    long PackedSize,
    string Packing);

/// <summary>The files of the full v1.40 game, as signed by the publisher.</summary>
public sealed record GameInstallList(
    string Kind,
    int Format,
    string BuiltAt,
    StockExePin StockExe,
    IReadOnlyList<GameFileEntry> Files);

/// <summary>The hosted document: the exact signed JSON text of a <see cref="GameInstallList"/> and its signature.</summary>
public sealed record SignedGameInstallList(string SignedManifest, SignatureBlock Signature)
{
    public static SignedGameInstallList Create(GameInstallList list, PublisherKeyFile key, StockExePin? stockExe = null)
    {
        GameInstallRules.Validate(list, stockExe);
        string text = JsonSerializer.Serialize(list, ProtocolJson.CanonicalManifestOptions);
        return new SignedGameInstallList(text, Ed25519Signing.SignUtf8(text, key));
    }

    /// <summary>Checks the signature before it reads the list, then checks every entry.</summary>
    public static GameInstallList Verify(string json, string publicKey, StockExePin? stockExe = null)
    {
        try
        {
            SignedGameInstallList? signed = JsonSerializer.Deserialize<SignedGameInstallList>(json, ProtocolJson.Options);
            if (string.IsNullOrEmpty(signed?.SignedManifest))
            {
                throw new ManifestVerificationException("The game file list has no signed content.");
            }

            Ed25519Signing.VerifyUtf8(signed.SignedManifest, signed.Signature, publicKey);
            GameInstallList? list = JsonSerializer.Deserialize<GameInstallList>(signed.SignedManifest, ProtocolJson.Options);
            GameInstallRules.Validate(list, stockExe);
            return list!;
        }
        catch (JsonException ex)
        {
            throw new ManifestVerificationException($"The game file list is not valid JSON: {ex.Message}", ex);
        }
    }
}

/// <summary>
/// Rules for the full-game file list. They are separate from <see cref="AllowlistRules"/> on purpose: client updates
/// still can never contain <c>BLR.exe</c>, and a game list can never contain the files that updates own.
/// </summary>
public static class GameInstallRules
{
    /// <summary>Part of the signed text, so a signed client release can never pass as a game list.</summary>
    public const string Kind = "blr-game-install";

    public const int Format = 1;
    public const string PackingNone = "none";
    public const string PackingDeflate = "deflate";

    /// <summary>Folder inside the install that holds unfinished downloads. It is removed when the install is complete.</summary>
    public const string StateFolder = ".blrc-install";

    private static readonly HashSet<string> DeviceNames = new(
        ["CON", "PRN", "AUX", "NUL", .. Enumerable.Range(1, 9).SelectMany(static n => new[] { $"COM{n}", $"LPT{n}" })],
        StringComparer.OrdinalIgnoreCase);

    /// <summary>The game and the player change files in these folders, so a repair only brings back missing ones.</summary>
    private static readonly string[] ChangedByGame =
    [
        "FoxGame/Config/", "FoxGame/Localization/", "FoxGame/Logs/", "FoxGame/UserScreens/", "FoxGame/ScreenShots/", "Binaries/Win32/pb/"
    ];

    public static string GetInstallMode(string path)
        => ChangedByGame.Any(folder => path.StartsWith(folder, StringComparison.OrdinalIgnoreCase))
            ? BlrConstants.InstallModeIfMissing
            : BlrConstants.InstallModeEnforce;

    /// <summary>Returns why a game list may not contain <paramref name="path"/>, or <see langword="null"/>.</summary>
    public static string? FindPathProblem(string? path)
    {
        if (!AllowlistRules.TryNormalizeRelativePath(path, out string? normalized, out string? error))
        {
            return error;
        }

        if (normalized != path)
        {
            return $"Path '{path}' must use forward slashes.";
        }

        foreach (string segment in path.Split('/'))
        {
            if (segment.AsSpan().IndexOfAny("<>\"|?*") >= 0 || DeviceNames.Contains(segment.Split('.')[0].TrimEnd()))
            {
                return $"Windows does not allow the name '{segment}' in '{path}'.";
            }

            if (segment.Contains(".before-", StringComparison.OrdinalIgnoreCase))
            {
                return $"'{path}' is a backup file, not a game file.";
            }
        }

        if (path.Equals(BlrConstants.Dinput8RelativePath, StringComparison.OrdinalIgnoreCase) ||
            path.Equals(BlrConstants.BlrIniRelativePath, StringComparison.OrdinalIgnoreCase))
        {
            return $"'{path}' comes with client updates, not with the game.";
        }

        return path.StartsWith(StateFolder + "/", StringComparison.OrdinalIgnoreCase) ? $"'{path}' is reserved for the installer." : null;
    }

    public static void Validate(GameInstallList? list, StockExePin? stockExe = null)
    {
        stockExe ??= StockExePin.Default;
        if (list is null || list.Kind != Kind || list.Format != Format)
        {
            throw new ManifestVerificationException("This is not a game file list that this launcher understands.");
        }

        if (list.StockExe != stockExe || list.Files is null)
        {
            throw new ManifestVerificationException("The game file list is not for stock v1.40 BLR.exe.");
        }

        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (GameFileEntry file in list.Files)
        {
            if (FindPathProblem(file?.Path) is { } problem)
            {
                throw new ManifestVerificationException(problem);
            }

            bool packingIsValid = file!.Packing == PackingNone ? file.PackedSize == file.Size : file.Packing == PackingDeflate && file.PackedSize > 0;
            if (file.Size < 0 || file.Offset < 0 || file.Offset > long.MaxValue - Math.Max(0, file.PackedSize) || !packingIsValid ||
                !Sha256Helper.IsValidHexSha256(file.Sha256) ||
                !AllowlistRules.IsValidInstallMode(file.InstallMode) ||
                !AllowlistRules.TryNormalizeRelativePath(file.Source, out string? source, out _) || source != file.Source)
            {
                throw new ManifestVerificationException($"The game file list has invalid data for '{file.Path}'.");
            }

            if (!paths.Add(file.Path))
            {
                throw new ManifestVerificationException($"The game file list contains '{file.Path}' twice.");
            }
        }

        foreach (string path in paths)
        {
            for (int slash = path.IndexOf('/'); slash > 0; slash = path.IndexOf('/', slash + 1))
            {
                if (paths.Contains(path[..slash]))
                {
                    throw new ManifestVerificationException($"'{path[..slash]}' is both a file and a folder in the game file list.");
                }
            }
        }

        GameFileEntry? exe = list.Files.FirstOrDefault(f => f.Path == stockExe.Path);
        if (exe is null || exe.Size != stockExe.Size || exe.Sha256 != stockExe.Sha256 || exe.InstallMode != BlrConstants.InstallModeEnforce)
        {
            throw new ManifestVerificationException("The game file list does not contain stock v1.40 BLR.exe.");
        }
    }
}
