namespace BlrClientUpdate.Launcher;

/// <summary>
/// Where the full game comes from, and whether the launcher offers to install it at all.
/// </summary>
/// <param name="Enabled">The main switch. While it is off, the launcher shows nothing and sends no request.</param>
/// <param name="ListUrl">Address of the signed file list that <c>blr-cu game-list</c> wrote.</param>
/// <param name="FileUrls">
/// Folders with the hosted game, in order of preference. When one fails, the launcher continues with the next one.
/// Every downloaded file is checked against the signed list, so a source does not have to be trusted.
/// </param>
public sealed record GameInstallOptions(bool Enabled, string ListUrl, IReadOnlyList<string> FileUrls)
{
    /// <summary>
    /// SWITCHED OFF. To turn the installer on, follow "Full Game Installer" in README.md, then fill in the addresses
    /// here, set <c>Enabled</c> to true and publish a launcher release.
    /// </summary>
    public static GameInstallOptions Current { get; } = new(
        Enabled: false,
        ListUrl: "",
        FileUrls: []);

    public bool IsAvailable => Enabled && ListUrl.Length > 0 && FileUrls.Count > 0;
}
