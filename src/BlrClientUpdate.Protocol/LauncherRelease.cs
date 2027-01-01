using System.Text.Json;

namespace BlrClientUpdate.Protocol;

/// <summary>A new version of the launcher program itself, as signed with the launcher key.</summary>
public sealed record LauncherRelease(
    string Kind,
    int Format,
    string Channel,
    string Version,
    string Notes,
    string BuiltAt,
    long Size,
    string Sha256)
{
    /// <summary>Part of the signed text, so no other signed document can pass as a launcher release.</summary>
    public const string ReleaseKind = "blrc-launcher";

    public const int CurrentFormat = 1;
    public const string BetaChannel = "beta";
    public const string LiveChannel = "live";

    /// <summary>Upper limit for the program file. Today's single-file launcher is below 200 MB.</summary>
    public const long MaxSize = 1024L * 1024 * 1024;

    /// <summary>Address of the signed file of a channel, relative to the launcher update address.</summary>
    public static string GetManifestPath(string channel) => $"/v1/{channel}/launcher.json";

    /// <summary>Address of a program file, relative to the launcher update address.</summary>
    public static string GetFilePath(string sha256) => $"/v1/files/{sha256}";

    public static void Validate(LauncherRelease? release)
    {
        if (release is not { Kind: ReleaseKind, Format: CurrentFormat })
        {
            throw new ManifestVerificationException("This is not a launcher release.");
        }

        if (!LauncherVersion.TryParse(release.Version, out LauncherVersion? version))
        {
            throw new ManifestVerificationException($"The launcher release has an invalid version '{release.Version}'.");
        }

        // A final version may go to the beta channel: that is how testers leave the beta.
        if (release.Channel is not (BetaChannel or LiveChannel) || (release.Channel == LiveChannel && version.IsBeta))
        {
            throw new ManifestVerificationException($"Launcher {version} can't be released on the channel '{release.Channel}'.");
        }

        if (release.Size is <= 0 or > MaxSize || !Sha256Helper.IsValidHexSha256(release.Sha256, allowUppercase: false))
        {
            throw new ManifestVerificationException("The launcher release has an invalid size or SHA-256.");
        }

        if (release.Notes is null || string.IsNullOrWhiteSpace(release.BuiltAt))
        {
            throw new ManifestVerificationException("The launcher release has no notes or build time.");
        }
    }
}

/// <summary>The hosted document: the exact signed JSON text of a <see cref="LauncherRelease"/> and its signature.</summary>
public sealed record SignedLauncherRelease(string SignedRelease, SignatureBlock Signature)
{
    public static SignedLauncherRelease Create(LauncherRelease release, PublisherKeyFile key)
    {
        LauncherRelease.Validate(release);
        string text = JsonSerializer.Serialize(release, ProtocolJson.CanonicalManifestOptions);
        return new SignedLauncherRelease(text, Ed25519Signing.SignUtf8(text, key));
    }

    /// <summary>Checks the signature before it reads the release, then checks every field and the channel.</summary>
    public static LauncherRelease Verify(string json, string publicKey, string channel)
    {
        try
        {
            SignedLauncherRelease? signed = JsonSerializer.Deserialize<SignedLauncherRelease>(json, ProtocolJson.Options);
            if (string.IsNullOrEmpty(signed?.SignedRelease))
            {
                throw new ManifestVerificationException("The launcher release has no signed content.");
            }

            Ed25519Signing.VerifyUtf8(signed.SignedRelease, signed.Signature, publicKey);
            LauncherRelease? release = JsonSerializer.Deserialize<LauncherRelease>(signed.SignedRelease, ProtocolJson.Options);
            LauncherRelease.Validate(release);
            return release!.Channel == channel
                ? release
                : throw new ManifestVerificationException($"The launcher release is for the channel '{release.Channel}', not '{channel}'.");
        }
        catch (JsonException ex)
        {
            throw new ManifestVerificationException($"The launcher release is not valid JSON: {ex.Message}", ex);
        }
    }
}
