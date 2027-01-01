using System.IO;
using System.Text;
using System.Text.Json;
using BlrClientUpdate.Launcher;
using BlrClientUpdate.Protocol;
using Xunit;

namespace BlrClientUpdate.Tests;

public sealed class ProtocolTests
{
    private const string SampleSha256A = "01dec612b307d1a7c77bb6c45429acad825a390c52b7b03c048a8f67e83d4c0d";
    private const string SampleSha256B = "da39536510334b03f58b3a42207ec90e8507bf98d585372217ca525f56ea1551";

    [Fact]
    public void StockConstants_AndDefaultPublisherFingerprint_MatchSpec()
    {
        Assert.Equal($"BLRC Launcher 1.40 {BlrConstants.Version.DisplayText}", BlrConstants.LauncherDisplayTitle);
        Assert.Equal($"v{BlrConstants.Version}", BlrConstants.ProgramVersion);
        Assert.Equal($"BLRC-Launcher/v{BlrConstants.Version}", BlrConstants.UserAgent);
        Assert.Equal("Binaries/Win32/BLR.exe", BlrConstants.StockExeRelativePath);
        Assert.Equal(20_518_400L, BlrConstants.StockExeSize);
        Assert.Equal(
            "4032ed1c45e717757a280e4cfe2408bb0c4e366676b785f0ffd177c3054c13a5",
            BlrConstants.StockExeSha256);
        Assert.Equal(5020, BlrConstants.DefaultAdminPort);
        Assert.Equal(5120, BlrConstants.DefaultPublicPort);

        Assert.Equal("https://client-updates.blr-au.com", LauncherSettingsService.V107UpdateUrl);
        Assert.Equal(
            BlrConstants.Version.IsBeta ? "https://client-updates-beta.blr-au.com" : "https://client-updates-r2.blr-au.com",
            LauncherSettingsService.DefaultUpdateUrl);
        Assert.Equal("We/s+4fIQf3EKDRKuCtg25pKtyoi6YP9gMNV8noCC1U=", LauncherSettingsService.DefaultPublisherPublicKey);
        string computedFp = Ed25519Signing.ComputeFingerprintFromBase64(
            LauncherSettingsService.DefaultPublisherPublicKey);
        Assert.Equal(LauncherSettingsService.DefaultPublisherKeyFingerprint, computedFp);
        Assert.Equal("9ded:5678:4082:b209:7b18:ed58:9733:bcef", computedFp);
    }

    [Theory]
    [InlineData("Binaries/Win32/dinput8.dll", BlrConstants.InstallModeEnforce)]
    [InlineData("Binaries/Win32/blr.ini", BlrConstants.InstallModeIfMissing)]
    [InlineData("FoxGame/DLC/PCConsole/WeaponDLC_CompoundBow/FoxGameContent_DLC_Bow_SF.upk", BlrConstants.InstallModeEnforce)]
    [InlineData("FoxGame/DLC/PCConsole/WeaponDLC_AR3/BaseTextures_WeaponDLC_AR3.tfc", BlrConstants.InstallModeEnforce)]
    [InlineData("FoxGame/DLC/PCConsole/WeaponDLC_CR2/FoxWeapon.ini", BlrConstants.InstallModeEnforce)]
    [InlineData("FoxGame/Localization/INT/FoxGameContent_DLC_Bow.int", BlrConstants.InstallModeIfMissing)]
    [InlineData("FoxGame/Localization/INT/FoxGameContent_DLC_AR3.int", BlrConstants.InstallModeIfMissing)]
    [InlineData("FoxGame/CookedPCConsole/SB_DLC_CompoundBow.bnk", BlrConstants.InstallModeEnforce)]
    [InlineData("FoxGame/CookedPCConsole/SB_DLC_CR2.bnk", BlrConstants.InstallModeEnforce)]
    public void AllowlistRules_AcceptsValidPaths_AndResolvesDefaultInstallMode(
        string relativePath,
        string expectedDefaultMode)
    {
        Assert.Null(AllowlistRules.ValidateManifestPath(relativePath));
        Assert.True(AllowlistRules.IsAllowedManifestPath(relativePath));
        Assert.Equal(expectedDefaultMode, AllowlistRules.GetDefaultInstallMode(relativePath));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Binaries/Win32/BLR.exe")]
    [InlineData("BLR.exe")]
    [InlineData("FoxGame/DLC/PCConsole/BLR.exe")]
    [InlineData("FoxGame/DLC/PCConsole/blr.exe")]
    [InlineData("FoxGame/Config/PCConsole/Cooked/config.bin")]
    [InlineData("config.bin")]
    [InlineData("FoxGame/DLC/PCConsole/config.bin")]
    [InlineData("Binaries/Win32/dinput8.dll.before-offer-index")]
    [InlineData("FoxGame/DLC/PCConsole/WeaponDLC_AR3/FoxGameContent_DLC_AR3_SF.upk.before-camo")]
    [InlineData("FoxGame/CookedPCConsole/SB_DLC_AR3.bnk.before-release-rumble")]
    [InlineData("../Binaries/Win32/dinput8.dll")]
    [InlineData("FoxGame/DLC/../../Binaries/Win32/dinput8.dll")]
    [InlineData("FoxGame/DLC/./test.upk")]
    [InlineData("/Binaries/Win32/dinput8.dll")]
    [InlineData("\\Binaries\\Win32\\dinput8.dll")]
    [InlineData("C:/Binaries/Win32/dinput8.dll")]
    [InlineData("FoxGame/DLC/test.upk:Zone.Identifier")]
    [InlineData("Binaries\\Win32\\dinput8.dll")]
    [InlineData("FoxGame\\DLC\\PCConsole\\WeaponDLC_CompoundBow\\FoxWeapon.ini")]
    [InlineData("FoxGame/DLC/")]
    [InlineData("FoxGame/CookedPCConsole/FoxGame.upk")]
    [InlineData("FoxGame/CookedPCConsole/SB_DLC_.bnk")]
    [InlineData("FoxGame/CookedPCConsole/Sub/SB_DLC_Bow.bnk")]
    [InlineData("FoxGame/Localization/INT/FoxMenuUI.int")]
    [InlineData("FoxGame/Localization/INT/FoxGameContent_DLC_.int")]
    [InlineData("FoxGame/Localization/INT/Nested/FoxGameContent_DLC_Bow.int")]
    [InlineData("Binaries/Win32/other.dll")]
    public void AllowlistRules_HardRejectsForbiddenTraversalUnnormalizedAndOffAllowlistPaths(string badPath)
    {
        Assert.False(AllowlistRules.IsAllowedManifestPath(badPath));
        Assert.NotNull(AllowlistRules.ValidateManifestPath(badPath));
        Assert.Throws<AllowlistViolationException>(() => AllowlistRules.EnsureAllowedManifestPath(badPath));
    }

    [Fact]
    public void AllowlistRules_ResolveSafeDestination_EnforcesLiveRootContainment()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"blr-cu-proto-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            string resolved = AllowlistRules.ResolveSafeDestination(tempRoot, "Binaries/Win32/dinput8.dll");
            Assert.Equal(Path.Combine(tempRoot, "Binaries", "Win32", "dinput8.dll"), resolved);

            Assert.Throws<AllowlistViolationException>(
                () => AllowlistRules.ResolveSafeDestination(tempRoot, "Binaries/Win32/BLR.exe"));
            Assert.Throws<AllowlistViolationException>(
                () => AllowlistRules.ResolveSafeDestination(tempRoot, "../outside.dll"));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void ReleaseVersion_OrdersByNumericRevision_AndRejectsLeadingZeros()
    {
        ReleaseVersion v0 = ReleaseVersion.Parse("v140-build-v1.0.0");
        ReleaseVersion v1 = ReleaseVersion.Parse("v140-build-v1.0.1");
        ReleaseVersion v2 = ReleaseVersion.Parse("v140-build-v1.0.2");
        ReleaseVersion v10 = ReleaseVersion.Parse("v140-build-v1.0.10");

        Assert.Equal(0, v0.Revision);
        Assert.Equal(2, v2.Revision);
        Assert.Equal(10, v10.Revision);

        Assert.True(v0 < v1);
        Assert.True(v1 < v2);
        Assert.True(v2 < v10);
        Assert.True(v10 > v2);
        Assert.True(ReleaseVersion.Compare("v140-build-v1.0.2", "v140-build-v1.0.10") < 0);
        Assert.Equal(ReleaseVersion.Parse("v140-build-v1.0.3"), v2.Next());

        ReleaseVersion v1038 = ReleaseVersion.Parse("v140-build-v1.0.38");
        ReleaseVersion v111 = ReleaseVersion.Parse("v140-build-v1.1.1");
        Assert.True(v1038 < v111);
        Assert.True(ReleaseVersion.Compare("v140-build-v1.1.1", "v140-build-v1.0.38") > 0);
        Assert.Equal(ReleaseVersion.Parse("v140-build-v1.1.2"), v111.Next());
        Assert.Equal(1, v111.Major);
        Assert.Equal(1, v111.Minor);
        Assert.Equal(1, v111.Patch);

        string[] invalidVersions =
        [
            "",
            "v140-build-v1.0.01",
            "v140-build-v1.0.00",
            "v140-build-v1.0.-1",
            "v140-build-v1.1.01",
            "v140-build-v01.1.1",
            "v140-build-v1.1",
            "v1.0.1",
            "v140-build-v1.0.1\n",
            "v140-build-v1.0.abc",
            "v140-build-v1.1.0B",
            "v140-build-v1.1.0bb",
            "v140-build-v1.1.0-b"
        ];

        foreach (string invalid in invalidVersions)
        {
            Assert.False(ReleaseVersion.IsValid(invalid));
            Assert.False(ReleaseVersion.TryParse(invalid, out _));
            Assert.Throws<FormatException>(() => ReleaseVersion.Parse(invalid));
        }
    }

    [Fact]
    public void Ed25519Signing_AndManifestVerifier_RoundTripsValidSignedEnvelope()
    {
        PublisherKeyFile keyPair = Ed25519Signing.GenerateKeyPair();
        ManifestFileEntry[] files =
        [
            new ManifestFileEntry(
                "FoxGame/Localization/INT/FoxGameContent_DLC_Bow.int",
                2854,
                SampleSha256B,
                BlrConstants.InstallModeEnforce),
            new ManifestFileEntry(
                "Binaries/Win32/dinput8.dll",
                16896,
                SampleSha256A,
                BlrConstants.InstallModeEnforce),
            new ManifestFileEntry(
                "Binaries/Win32/blr.ini",
                512,
                SampleSha256A,
                BlrConstants.InstallModeIfMissing)
        ];

        SignedReleaseEnvelope envelope = ManifestSerializer.CreateSignedEnvelope(
            version: "v140-build-v1.0.1",
            files: files,
            publisherKey: keyPair,
            notes: "Initial test release");

        // ManifestSerializer sorts files ordinally by path.
        Assert.Equal("Binaries/Win32/blr.ini", envelope.Files[0].Path);
        Assert.Equal("Binaries/Win32/dinput8.dll", envelope.Files[1].Path);
        Assert.Equal("FoxGame/Localization/INT/FoxGameContent_DLC_Bow.int", envelope.Files[2].Path);

        string json = ManifestSerializer.SerializeEnvelope(envelope, indented: true);
        (SignedReleaseEnvelope parsedEnvelope, ClientReleaseManifest parsedManifest) =
            ManifestVerifier.VerifyAndParseJson(json, keyPair.PublicKey);

        Assert.Equal("v140-build-v1.0.1", parsedManifest.Version);
        Assert.Equal("Initial test release", parsedManifest.Notes);
        Assert.Equal(StockExePin.Default, parsedManifest.StockExe);
        Assert.Equal(3, parsedEnvelope.Files.Count);
    }

    [Fact]
    public void ManifestVerifier_RejectsTamperedSignedManifest_AndWrongPublisherKey()
    {
        PublisherKeyFile trustedKey = Ed25519Signing.GenerateKeyPair();
        PublisherKeyFile attackerKey = Ed25519Signing.GenerateKeyPair();

        SignedReleaseEnvelope validEnvelope = ManifestSerializer.CreateSignedEnvelope(
            version: "v140-build-v1.0.1",
            files:
            [
                new ManifestFileEntry("Binaries/Win32/dinput8.dll", 16896, SampleSha256A)
            ],
            publisherKey: trustedKey,
            notes: "Clean release");

        // 1. Tamper signed_manifest UTF-8 bytes by changing one SHA-256 character.
        string tamperedInner = validEnvelope.SignedManifest.Replace(
            SampleSha256A,
            "ffffffffb307d1a7c77bb6c45429acad825a390c52b7b03c048a8f67e83d4c0d",
            StringComparison.Ordinal);
        SignedReleaseEnvelope tamperedEnvelope = validEnvelope with { SignedManifest = tamperedInner };

        Assert.Throws<SignatureVerificationException>(
            () => ManifestVerifier.VerifyAndParse(tamperedEnvelope, trustedKey.PublicKey));

        // 2. Verify valid envelope against a different pinned publisher public key -> rejected.
        Assert.Throws<SignatureVerificationException>(
            () => ManifestVerifier.VerifyAndParse(validEnvelope, attackerKey.PublicKey));

        // 3. Envelope signed by attackerKey when launcher pins trustedKey -> rejected.
        SignedReleaseEnvelope attackerSigned = ManifestSerializer.CreateSignedEnvelope(
            version: "v140-build-v1.0.2",
            files:
            [
                new ManifestFileEntry("Binaries/Win32/dinput8.dll", 16896, SampleSha256B)
            ],
            publisherKey: attackerKey,
            notes: "Attacker release");

        Assert.Throws<SignatureVerificationException>(
            () => ManifestVerifier.VerifyAndParse(attackerSigned, trustedKey.PublicKey));
    }

    [Fact]
    public void ManifestVerifier_RejectsMismatchedOuterInnerFields_AndAlteredStockExePin()
    {
        PublisherKeyFile keyPair = Ed25519Signing.GenerateKeyPair();

        SignedReleaseEnvelope validEnvelope = ManifestSerializer.CreateSignedEnvelope(
            version: "v140-build-v1.0.2",
            files:
            [
                new ManifestFileEntry("Binaries/Win32/dinput8.dll", 16896, SampleSha256A)
            ],
            publisherKey: keyPair,
            notes: "Signed notes");

        // Mismatched outer version
        Assert.Throws<ManifestVerificationException>(
            () => ManifestVerifier.VerifyAndParse(
                validEnvelope with { Version = "v140-build-v1.0.99" },
                keyPair.PublicKey));

        // Mismatched outer notes
        Assert.Throws<ManifestVerificationException>(
            () => ManifestVerifier.VerifyAndParse(
                validEnvelope with { Notes = "Modified outer notes" },
                keyPair.PublicKey));

        // Mismatched outer files hash
        Assert.Throws<ManifestVerificationException>(
            () => ManifestVerifier.VerifyAndParse(
                validEnvelope with
                {
                    Files = [new ManifestFileEntry("Binaries/Win32/dinput8.dll", 16896, SampleSha256B)]
                },
                keyPair.PublicKey));

        // Mismatched outer stock_exe pin
        var badPin = new StockExePin(BlrConstants.StockExeRelativePath, 12345L, SampleSha256A);
        Assert.Throws<ManifestVerificationException>(
            () => ManifestVerifier.VerifyAndParse(
                validEnvelope with { StockExe = badPin },
                keyPair.PublicKey));

        // Altered stock_exe pin INSIDE signed_manifest, even with a cryptographically valid signature!
        var forgedInner = new ClientReleaseManifest(
            Format: BlrConstants.CurrentManifestFormat,
            Version: "v140-build-v1.0.3",
            Notes: "Forged stock pin",
            BuiltAt: ManifestSerializer.FormatTimestampUtc(DateTimeOffset.UtcNow),
            StockExe: badPin,
            Files: [new ManifestFileEntry("Binaries/Win32/dinput8.dll", 16896, SampleSha256A)]);

        string forgedJson = JsonSerializer.Serialize(forgedInner, ProtocolJson.CanonicalManifestOptions);
        SignatureBlock validSigOverForged = Ed25519Signing.SignUtf8(forgedJson, keyPair);
        var forgedEnvelope = new SignedReleaseEnvelope(
            Version: forgedInner.Version,
            Notes: forgedInner.Notes,
            PublishedAt: forgedInner.BuiltAt,
            StockExe: forgedInner.StockExe,
            Files: forgedInner.Files,
            SignedManifest: forgedJson,
            Signature: validSigOverForged);

        Assert.Throws<ManifestVerificationException>(
            () => ManifestVerifier.VerifyAndParse(forgedEnvelope, keyPair.PublicKey));
    }

    [Fact]
    public void PublisherKeyFile_SaveAndLoad_RoundTripsAndDetectsMismatchedPublicKey()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"blr-cu-key-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string keyPath = Path.Combine(tempDir, "publisher-key.json");
            PublisherKeyFile generated = Ed25519Signing.GenerateKeyPair();
            Ed25519Signing.SaveKeyFile(keyPath, generated);

            PublisherKeyFile loaded = Ed25519Signing.LoadKeyFile(keyPath);
            Assert.Equal(generated.PublicKey, loaded.PublicKey);
            Assert.Equal(generated.PrivateKey, loaded.PrivateKey);
            Assert.Equal(generated.Fingerprint, loaded.Fingerprint);

            PublisherKeyFile other = Ed25519Signing.GenerateKeyPair();
            Assert.Throws<SignatureVerificationException>(
                () => Ed25519Signing.ValidateKeyFile(loaded with { PublicKey = other.PublicKey }));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
