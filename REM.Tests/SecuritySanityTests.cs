using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using REM.Controls;
using REM.Models;
using REM.Services;
using Xunit;

namespace REM.Tests;

public sealed class SecuritySanityTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "REM", "REM.csproj")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate REM repository root.");
    }

    private static byte[] CreateMinimalValidPeBytes(int sizeBytes = 70_000, byte fillByte = 0)
    {
        var bytes = new byte[sizeBytes];
        Array.Fill(bytes, fillByte);
        bytes[0] = (byte)'M';
        bytes[1] = (byte)'Z';
        bytes[0x3C] = 0x80;
        bytes[0x3D] = 0x00;
        bytes[0x3E] = 0x00;
        bytes[0x3F] = 0x00;
        bytes[0x80] = (byte)'P';
        bytes[0x81] = (byte)'E';
        bytes[0x82] = 0x00;
        bytes[0x83] = 0x00;
        return bytes;
    }

    private sealed class TempDirScope : IDisposable
    {
        public string Path { get; }

        public TempDirScope()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "REM_SecurityTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                {
                    Directory.Delete(Path, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    private sealed class FakeWebSocket : WebSocket
    {
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => WebSocketState.Open;
        public override string? SubProtocol => null;
        public override void Abort() { }
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Dispose() { }
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) =>
            Task.FromResult(new WebSocketReceiveResult(0, WebSocketMessageType.Close, true));
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Fact]
    public void S1_ToolIntegrityHelper_ValidPeAndHash_Passes_And_FailsClosed()
    {
        using var dir = new TempDirScope();
        var exePath = Path.Combine(dir.Path, "valid_tool.exe");
        var peBytes = CreateMinimalValidPeBytes();
        File.WriteAllBytes(exePath, peBytes);
        var sha256 = Convert.ToHexString(SHA256.HashData(peBytes)).ToLowerInvariant();

        var ok = ToolIntegrityHelper.ValidateExecutableAndHash(exePath, expectedSha256Hex: sha256);
        Assert.True(ok.Valid, ok.Error);
        Assert.Equal(sha256, ok.Sha256Hex);

        var wrongHash = ToolIntegrityHelper.ValidateExecutableAndHash(
            exePath,
            expectedSha256Hex: new string('a', 64));
        Assert.False(wrongHash.Valid);
        Assert.Contains("mismatch", wrongHash.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        var failClosed = ToolIntegrityHelper.ValidateExecutableAndHash(
            exePath,
            expectedSha256Hex: null,
            expectedSignerContains: null,
            requireVerification: true);
        Assert.False(failClosed.Valid);
        Assert.Contains("unverified", failClosed.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void S1_ToolIntegrityHelper_RejectsFakeMzWithoutPeHeader()
    {
        using var dir = new TempDirScope();
        var fakeExe = Path.Combine(dir.Path, "fake_mz.exe");
        var bytes = new byte[70_000];
        bytes[0] = (byte)'M';
        bytes[1] = (byte)'Z';
        bytes[0x3C] = 0x80;
        File.WriteAllBytes(fakeExe, bytes);
        var sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

        var res = ToolIntegrityHelper.ValidateExecutableAndHash(fakeExe, expectedSha256Hex: sha256);
        Assert.False(res.Valid);
        Assert.Contains("PE", res.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void S1_ToolIntegrityHelper_ValidateFileSha256_And_ParseSha256Sums()
    {
        using var dir = new TempDirScope();
        var archivePath = Path.Combine(dir.Path, "archive.zip");
        var data = new byte[4096];
        RandomNumberGenerator.Fill(data);
        File.WriteAllBytes(archivePath, data);
        var actualHex = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

        var good = ToolIntegrityHelper.ValidateFileSha256(archivePath, actualHex);
        Assert.True(good.Valid, good.Error);

        var bad = ToolIntegrityHelper.ValidateFileSha256(archivePath, new string('f', 64));
        Assert.False(bad.Valid);

        const string sums = """
            1111111111111111111111111111111111111111111111111111111111111111  other-tool.tar.gz
            AABBCCDDEEFF00112233445566778899AABBCCDDEEFF00112233445566778899 *yt-dlp.exe
            9999999999999999999999999999999999999999999999999999999999999999  ffmpeg-master-latest-win64-gpl.zip
            """;

        Assert.Equal(
            "aabbccddeeff00112233445566778899aabbccddeeff00112233445566778899",
            ToolIntegrityHelper.ParseSha256Sums(sums, "yt-dlp.exe"));
        Assert.Equal(
            "9999999999999999999999999999999999999999999999999999999999999999",
            ToolIntegrityHelper.ParseSha256Sums(sums, "ffmpeg-master-latest-win64-gpl.zip"));
        Assert.Null(ToolIntegrityHelper.ParseSha256Sums(sums, "missing.exe"));
    }

    [Fact]
    public void S1_ToolIntegrityHelper_Authenticode_VerifiesSoloistAndRejectsUnsignedOrWrongPublisher()
    {
        var repoRoot = FindRepoRoot();
        var soloistPath = Path.Combine(repoRoot, "REM", "Tools", "soloist.exe");
        Assert.True(File.Exists(soloistPath), $"Missing bundled soloist at {soloistPath}");

        var validSig = ToolIntegrityHelper.ValidateExecutableAndHash(
            soloistPath,
            expectedSignerContains: "Spotify AB");
        Assert.True(validSig.Valid, validSig.Error);

        var wrongPublisher = ToolIntegrityHelper.ValidateExecutableAndHash(
            soloistPath,
            expectedSignerContains: "NotSpotifyPublisher");
        Assert.False(wrongPublisher.Valid);

        using var dir = new TempDirScope();
        var unsignedExe = Path.Combine(dir.Path, "unsigned.exe");
        File.WriteAllBytes(unsignedExe, CreateMinimalValidPeBytes());

        var unsignedRes = ToolIntegrityHelper.ValidateExecutableAndHash(
            unsignedExe,
            expectedSignerContains: "Spotify AB");
        Assert.False(unsignedRes.Valid);
    }

    [Fact]
    public void S2_SecretProtectionService_EncryptsWithDpapi_And_RejectsTamperedCiphertext()
    {
        const string secret = "sk_rem_sensitive_token_12345";
        var protectedVal = SecretProtectionService.Protect(secret);

        Assert.StartsWith("dpapi:", protectedVal, StringComparison.Ordinal);
        Assert.NotEqual(secret, protectedVal);
        Assert.True(SecretProtectionService.IsProtected(protectedVal));
        Assert.Equal(secret, SecretProtectionService.Unprotect(protectedVal));

        Assert.Equal(string.Empty, SecretProtectionService.Protect(null));
        Assert.Equal(string.Empty, SecretProtectionService.Protect(""));
        Assert.Equal(string.Empty, SecretProtectionService.Unprotect("dpapi:not_valid_base64_@@@"));
        Assert.Equal(string.Empty, SecretProtectionService.Unprotect("dpapi:" + Convert.ToBase64String(new byte[] { 1, 2, 3, 4 })));
    }

    [Fact]
    public void S3_PasswordHasher_UsesPbkdf2_120k_And_UpgradesLegacyProfileOnVerify()
    {
        var (salt, hash) = PasswordHasher.HashPassword("StrongP@ssword!");
        Assert.StartsWith("pbkdf2-sha256$120000$", hash, StringComparison.Ordinal);
        Assert.False(PasswordHasher.NeedsUpgrade(hash));
        Assert.True(PasswordHasher.VerifyPassword("StrongP@ssword!", salt, hash));
        Assert.False(PasswordHasher.VerifyPassword("WrongPassword", salt, hash));

        var legacySaltBytes = RandomNumberGenerator.GetBytes(16);
        var legacySaltB64 = Convert.ToBase64String(legacySaltBytes);
        var legacyHashB64 = Convert.ToBase64String(
            PasswordHasher.ComputeLegacySaltedSha256(legacySaltBytes, "LegacyPass99"));

        Assert.True(PasswordHasher.NeedsUpgrade(legacyHashB64));
        Assert.True(PasswordHasher.VerifyPassword("LegacyPass99", legacySaltB64, legacyHashB64));
        Assert.False(PasswordHasher.VerifyPassword("WrongLegacy", legacySaltB64, legacyHashB64));

        using var dir = new TempDirScope();
        var dbPath = Path.Combine(dir.Path, "test_rem.db");
        var db = new DatabaseService(dbPath);
        db.Initialize();

        long profileId;
        using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Profiles (Name, AvatarColor, AvatarPath, PasswordSalt, PasswordHash, CreatedAt)
                VALUES ('TestUser', '#FF7843E6', NULL, $salt, $hash, '2026-01-01T00:00:00Z');
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("$salt", legacySaltB64);
            cmd.Parameters.AddWithValue("$hash", legacyHashB64);
            profileId = Convert.ToInt64(cmd.ExecuteScalar());
        }

        Assert.False(db.VerifyProfilePassword(profileId, "BadGuess"));

        Assert.True(db.VerifyProfilePassword(profileId, "LegacyPass99"));

        using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT PasswordHash FROM Profiles WHERE Id = $id;";
            cmd.Parameters.AddWithValue("$id", profileId);
            var upgradedHash = cmd.ExecuteScalar()?.ToString();
            Assert.NotNull(upgradedHash);
            Assert.StartsWith("pbkdf2-sha256$120000$", upgradedHash, StringComparison.Ordinal);
        }

        Assert.True(db.VerifyProfilePassword(profileId, "LegacyPass99"));
        Assert.False(db.VerifyProfilePassword(profileId, "BadGuess"));
    }

    [Fact]
    public void S4_WatchParty_TunnelBindsLoopback_And_SlotLimitIsAtomic()
    {
        Assert.Equal(IPAddress.Loopback, WatchPartyService.ResolveHostBindAddress(WatchPartyConnectionMode.CloudflareTunnel));
        Assert.Equal(IPAddress.Any, WatchPartyService.ResolveHostBindAddress(WatchPartyConnectionMode.DirectLan));

        using var service = new WatchPartyService();

        var reservedCount = 0;
        Parallel.For(0, 24, _ =>
        {
            if (service.TryReserveHandshakeSlot())
            {
                Interlocked.Increment(ref reservedCount);
            }
        });

        Assert.Equal(8, reservedCount);
        Assert.Equal(8, service.CurrentPendingHandshakeCount);

        for (var i = 0; i < 8; i++)
        {
            service.PromotePendingSlotToPeer(new WatchPartyService.ConnectedPeer
            {
                Id = Guid.NewGuid(),
                Socket = new FakeWebSocket(),
                SendLock = new SemaphoreSlim(1, 1),
                Name = $"Peer-{i}",
                Authenticated = true
            });
        }

        Assert.Equal(0, service.CurrentPendingHandshakeCount);
        Assert.Equal(8, service.CurrentActivePeerCount);

        for (var i = 0; i < 4; i++)
        {
            Assert.True(service.TryReserveHandshakeSlot());
        }

        Assert.False(service.TryReserveHandshakeSlot());
        service.ReleasePendingSlot();
        Assert.True(service.TryReserveHandshakeSlot());
    }

    [Fact]
    public void S5_WatchParty_PinConstantTime_And_RateLimitKeysBehindTunnel()
    {
        Assert.True(WatchPartyService.VerifyPinConstantTime("4829", "4829"));
        Assert.True(WatchPartyService.VerifyPinConstantTime("4829", " 4829 "));
        Assert.False(WatchPartyService.VerifyPinConstantTime("4829", "4820"));
        Assert.False(WatchPartyService.VerifyPinConstantTime("4829", null));

        var g1 = Guid.NewGuid();
        var g2 = Guid.NewGuid();
        var keyA = WatchPartyService.ResolveRateLimitClientKey(
            WatchPartyConnectionMode.CloudflareTunnel,
            IPAddress.Loopback,
            "Host: example.trycloudflare.com\r\nCF-Connecting-IP: 203.0.113.10\r\n",
            g1);
        var keyB = WatchPartyService.ResolveRateLimitClientKey(
            WatchPartyConnectionMode.CloudflareTunnel,
            IPAddress.Loopback,
            "Host: example.trycloudflare.com\r\nCF-Connecting-IP: 203.0.113.11\r\n",
            g2);
        var keyMissingHeader1 = WatchPartyService.ResolveRateLimitClientKey(
            WatchPartyConnectionMode.CloudflareTunnel,
            IPAddress.Loopback,
            "Host: example.trycloudflare.com\r\n",
            g1);
        var keyMissingHeader2 = WatchPartyService.ResolveRateLimitClientKey(
            WatchPartyConnectionMode.CloudflareTunnel,
            IPAddress.Loopback,
            "Host: example.trycloudflare.com\r\n",
            g2);

        Assert.Equal("cf:203.0.113.10", keyA);
        Assert.Equal("cf:203.0.113.11", keyB);
        Assert.NotEqual(keyA, keyB);
        Assert.NotEqual(keyMissingHeader1, keyMissingHeader2);
    }

    [Theory]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ", true)]
    [InlineData("https://commondatastorage.googleapis.com/gtv-videos-bucket/sample/BigBuckBunny.mp4", true)]
    [InlineData("http://127.0.0.1:8080/video.mp4", false)]
    [InlineData("http://localhost:9000/secret", false)]
    [InlineData("http://nas.local/movie.mkv", false)]
    [InlineData("http://192.168.1.50/cam.m3u8", false)]
    [InlineData("http://10.0.0.1/internal", false)]
    [InlineData("http://172.16.0.5/internal", false)]
    [InlineData("http://169.254.169.254/latest/meta-data/", false)]
    [InlineData("http://[::1]:8080/loopback", false)]
    [InlineData("file:///C:/Users/eyads/secret.mp4", false)]
    [InlineData("https://user:pass@example.com/video.mp4", false)]
    public void S6_WatchParty_RemoteMediaUrl_RejectsLocalhostPrivateAndSsrfUrls(string url, bool expectedSafe)
    {
        Assert.Equal(expectedSafe, WatchPartyService.IsSafeRemoteMediaUrl(url));
    }

    [Fact]
    public void S7_Soloist_UsesStdinAndEphemeralLoopbackPort_NeverCliKeyOrFixed9090()
    {
        var args = SpotifySoloistService.BuildDaemonArguments(
            @"C:\Data\Soloist",
            @"C:\Data\Soloist\Cache",
            512,
            80);

        Assert.Contains("127.0.0.1:0", args);
        Assert.DoesNotContain(args, a => a.Equals("-k", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(args, a => a.Equals("--api-key", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(args, a => a.Contains("9090", StringComparison.Ordinal));

        Assert.True(SpotifySoloistService.TryParseSoloistPortFile("54321", out var p1) && p1 == 54321);
        Assert.True(SpotifySoloistService.TryParseSoloistPortFile("127.0.0.1:61234\r\n", out var p2) && p2 == 61234);
        Assert.True(SpotifySoloistService.TryParseSoloistPortFile("[::1]:42000", out var p3) && p3 == 42000);
        Assert.False(SpotifySoloistService.TryParseSoloistPortFile("0", out _));
        Assert.False(SpotifySoloistService.TryParseSoloistPortFile("70000", out _));
        Assert.False(SpotifySoloistService.TryParseSoloistPortFile("not_a_port", out _));
        Assert.False(SpotifySoloistService.TryParseSoloistPortFile("", out _));
    }

    [Fact]
    public async Task S7_Soloist_ConfigureApiKeyViaStdin_SavesKeyWithoutBom()
    {
        var repoRoot = FindRepoRoot();
        var soloistPath = Path.Combine(repoRoot, "REM", "Tools", "soloist.exe");
        Assert.True(File.Exists(soloistPath), $"Missing bundled soloist at {soloistPath}");

        using var dir = new TempDirScope();
        var (ok, err) = await SpotifySoloistService.ConfigureSoloistApiKeyViaStdinAsync(
            soloistPath,
            dir.Path,
            "dummy_test_key_12345",
            CancellationToken.None);

        Assert.True(ok, err);
        Assert.Null(err);
        Assert.True(File.Exists(Path.Combine(dir.Path, "credentials", "api_key")));
    }

    [Fact]
    public void S8_WebView2Host_ShutdownIsSafeAndIdempotent()
    {
        var host = new WebView2Host();
        host.Shutdown();
        host.Shutdown();
    }

    [Theory]
    [InlineData("https://github.com/NaruExE/Rem/releases/latest/download/REM-win-x64.zip", true)]
    [InlineData("https://api.github.com/repos/NaruExE/Rem/releases/latest", true)]
    [InlineData("https://objects.githubusercontent.com/github-production-release-asset-2e65be/abc", true)]
    [InlineData("https://release-assets.githubusercontent.com/github-production-release-asset/abc", true)]
    [InlineData("https://raw.githubusercontent.com/NaruExE/Rem/main/README.md", true)]
    [InlineData("http://github.com/NaruExE/Rem/releases", false)]
    [InlineData("https://github.com:8443/NaruExE/Rem", false)]
    [InlineData("https://user@github.com/NaruExE/Rem", false)]
    [InlineData("https://github.com.evil.com/REM.zip", false)]
    [InlineData("https://evil.example/payload.zip", false)]
    public void S9_UpdateService_IsAllowedUpdateUrl(string url, bool expectedAllowed)
    {
        Assert.Equal(expectedAllowed, UpdateService.IsAllowedUpdateUrl(url));
    }

    [Theory]
    [InlineData("REM.dll", true)]
    [InlineData("Tools/aria2c.exe", true)]
    [InlineData("../evil.dll", false)]
    [InlineData("Tools/../../evil.dll", false)]
    [InlineData("..\\evil.dll", false)]
    [InlineData("/etc/passwd", false)]
    [InlineData("C:\\Windows\\System32\\cmd.exe", false)]
    [InlineData("\\\\attacker\\share\\evil.dll", false)]
    public void S9_UpdateService_TryResolveSafeRelativePath_BlocksTraversal(string relativePath, bool expectedValid)
    {
        using var dir = new TempDirScope();
        var ok = UpdateService.TryResolveSafeRelativePath(dir.Path, relativePath, out var resolved);
        Assert.Equal(expectedValid, ok);
        if (ok)
        {
            Assert.StartsWith(
                Path.GetFullPath(dir.Path).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                resolved,
                StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void S9_ReleaseWorkflow_PinsAllActionsByCommitSha_And_CmdScriptEnforcesSha256()
    {
        var repoRoot = FindRepoRoot();
        var workflowPath = Path.Combine(repoRoot, ".github", "workflows", "release.yml");
        var workflow = File.ReadAllText(workflowPath);

        var usesMatches = Regex.Matches(workflow, @"uses:\s*([^\s#]+)");
        Assert.True(usesMatches.Count >= 3, "Expected at least 3 GitHub Actions uses directives.");
        foreach (Match match in usesMatches)
        {
            var actionRef = match.Groups[1].Value;
            Assert.Matches(@"^[^@]+@[0-9a-f]{40}$", actionRef);
        }

        var cmdPath = Path.Combine(repoRoot, "Update-REM.cmd");
        var cmdText = File.ReadAllText(cmdPath);
        Assert.Contains("Test-AllowedUpdateUrl", cmdText, StringComparison.Ordinal);
        Assert.Contains("ZIP SHA-256 verification failed", cmdText, StringComparison.Ordinal);
        Assert.Contains("SHA256SUMS.txt", cmdText, StringComparison.Ordinal);
    }

    [Fact]
    public void S10_LicenseAndThirdPartyNoticesExist_And_UserArtUntouched()
    {
        var repoRoot = FindRepoRoot();

        var licensePath = Path.Combine(repoRoot, "LICENSE");
        Assert.True(File.Exists(licensePath), "Missing root LICENSE file.");
        Assert.Contains("MIT License", File.ReadAllText(licensePath), StringComparison.Ordinal);

        var noticesPath = Path.Combine(repoRoot, "THIRD-PARTY-NOTICES.txt");
        Assert.True(File.Exists(noticesPath), "Missing THIRD-PARTY-NOTICES.txt file.");
        var notices = File.ReadAllText(noticesPath);
        Assert.Contains("FFmpeg", notices, StringComparison.Ordinal);
        Assert.Contains("LibVLCSharp", notices, StringComparison.Ordinal);
        Assert.Contains("all-MiniLM-L6-v2", notices, StringComparison.Ordinal);

        var imagesDir = Path.Combine(repoRoot, "REM", "Assets", "Images");
        Assert.True(Directory.Exists(imagesDir), "REM\\Assets\\Images must remain intact.");
        Assert.NotEmpty(Directory.GetFiles(imagesDir));
    }
}
