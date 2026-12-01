using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace REM.Services;

public static class ToolIntegrityHelper
{
    private const uint WtdUiNone = 2;
    private const uint WtdRevokeNone = 0;
    private const uint WtdChoiceFile = 1;
    private const uint WtdStateActionVerify = 1;
    private const uint WtdStateActionClose = 2;
    private static readonly Guid ActionGenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WinTrustFileInfo
    {
        public uint cbStruct;
        public IntPtr pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WinTrustData
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid pgActionId, ref WinTrustData pWvtData);

    public static (bool Valid, string Sha256Hex, string? Error) ValidateFileSha256(
        string filePath,
        string expectedSha256Hex,
        long minBytes = 1024)
    {
        if (string.IsNullOrWhiteSpace(expectedSha256Hex))
        {
            return (false, string.Empty, "Expected SHA-256 hash is required.");
        }

        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return (false, string.Empty, "File does not exist.");
        }

        try
        {
            var info = new FileInfo(filePath);
            if (info.Length < minBytes)
            {
                return (false, string.Empty, $"File too small ({info.Length} bytes).");
            }

            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var sha = SHA256.Create();
            var hex = Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
            if (!string.Equals(hex, expectedSha256Hex.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return (false, hex, $"SHA-256 mismatch (got {hex}, expected {expectedSha256Hex.Trim()}).");
            }

            return (true, hex, null);
        }
        catch (Exception ex)
        {
            return (false, string.Empty, ex.Message);
        }
    }

    public static (bool Valid, string Sha256Hex, string? Error) ValidateExecutableAndHash(
        string filePath,
        string? expectedSha256Hex = null,
        long minBytes = 65_536,
        string? expectedSignerContains = null,
        bool requireVerification = true)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return (false, string.Empty, "Executable file does not exist.");
        }

        try
        {
            var info = new FileInfo(filePath);
            if (info.Length < minBytes)
            {
                return (false, string.Empty, $"File too small ({info.Length} bytes).");
            }

            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!TryValidatePeHeader(stream, info.Length, out var peError))
            {
                return (false, string.Empty, peError);
            }

            stream.Position = 0;
            using var sha = SHA256.Create();
            var hash = sha.ComputeHash(stream);
            var hex = Convert.ToHexString(hash).ToLowerInvariant();
            stream.Dispose();

            var hasHash = !string.IsNullOrWhiteSpace(expectedSha256Hex);
            var hasSigner = !string.IsNullOrWhiteSpace(expectedSignerContains);
            if (requireVerification && !hasHash && !hasSigner)
            {
                return (false, hex, "Refused unverified binary: expected SHA-256 or Authenticode signer is required.");
            }

            if (hasHash &&
                !string.Equals(hex, expectedSha256Hex!.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return (false, hex, $"SHA-256 mismatch (got {hex}, expected {expectedSha256Hex.Trim()}).");
            }

            if (hasSigner)
            {
                var (sigOk, _, sigErr) = VerifyAuthenticodeSignature(filePath, expectedSignerContains);
                if (!sigOk)
                {
                    return (false, hex, sigErr ?? "Authenticode signature verification failed.");
                }
            }

            return (true, hex, null);
        }
        catch (Exception ex)
        {
            return (false, string.Empty, ex.Message);
        }
    }

    public static (bool Valid, string SignerSubject, string? Error) VerifyAuthenticodeSignature(
        string filePath,
        string? expectedSignerContains = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            return (false, string.Empty, "Authenticode verification is supported on Windows only.");
        }

        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return (false, string.Empty, "Signed file does not exist.");
        }

        var pathPtr = IntPtr.Zero;
        var fileInfoPtr = IntPtr.Zero;
        var actionId = ActionGenericVerifyV2;
        var trustData = default(WinTrustData);

        try
        {
            var fullPath = Path.GetFullPath(filePath);
            pathPtr = Marshal.StringToHGlobalUni(fullPath);

            var fileInfo = new WinTrustFileInfo
            {
                cbStruct = (uint)Marshal.SizeOf<WinTrustFileInfo>(),
                pcwszFilePath = pathPtr,
                hFile = IntPtr.Zero,
                pgKnownSubject = IntPtr.Zero
            };

            fileInfoPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WinTrustFileInfo>());
            Marshal.StructureToPtr(fileInfo, fileInfoPtr, false);

            trustData = new WinTrustData
            {
                cbStruct = (uint)Marshal.SizeOf<WinTrustData>(),
                dwUIChoice = WtdUiNone,
                fdwRevocationChecks = WtdRevokeNone,
                dwUnionChoice = WtdChoiceFile,
                pFile = fileInfoPtr,
                dwStateAction = WtdStateActionVerify
            };

            // win32 WinVerifyTrust P/Invoke structs, idk why MS designed this API like a ransom note so dont touch it
            var status = WinVerifyTrust(IntPtr.Zero, ref actionId, ref trustData);
            if (status != 0)
            {
                return (false, string.Empty, $"WinVerifyTrust failed with code 0x{status:X8}.");
            }

#pragma warning disable SYSLIB0057
            using var baseCert = X509Certificate.CreateFromSignedFile(fullPath);
#pragma warning restore SYSLIB0057
            using var cert2 = new X509Certificate2(baseCert);
            var subject = cert2.Subject ?? string.Empty;

            if (!string.IsNullOrWhiteSpace(expectedSignerContains) &&
                !subject.Contains(expectedSignerContains.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return (false, subject, $"Unexpected Authenticode publisher '{subject}' (expected '{expectedSignerContains}').");
            }

            return (true, subject, null);
        }
        catch (Exception ex)
        {
            return (false, string.Empty, $"Authenticode check failed: {ex.Message}");
        }
        finally
        {
            if (trustData.hWVTStateData != IntPtr.Zero)
            {
                trustData.dwStateAction = WtdStateActionClose;
                _ = WinVerifyTrust(IntPtr.Zero, ref actionId, ref trustData);
            }

            if (fileInfoPtr != IntPtr.Zero) Marshal.FreeHGlobal(fileInfoPtr);
            if (pathPtr != IntPtr.Zero) Marshal.FreeHGlobal(pathPtr);
        }
    }

    public static string? ParseSha256Sums(string sumsText, string targetFileName)
    {
        if (string.IsNullOrWhiteSpace(sumsText) || string.IsNullOrWhiteSpace(targetFileName))
        {
            return null;
        }

        var wanted = Path.GetFileName(targetFileName.Trim());
        foreach (var rawLine in sumsText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length < 66 || line.StartsWith('#'))
            {
                continue;
            }

            var splitIdx = line.IndexOfAny([' ', '\t']);
            if (splitIdx != 64)
            {
                continue;
            }

            var hex = line[..64];
            if (!IsHex64(hex))
            {
                continue;
            }

            var filePart = line[(splitIdx + 1)..].Trim().TrimStart('*');
            var fileName = Path.GetFileName(filePart);
            if (string.Equals(fileName, wanted, StringComparison.OrdinalIgnoreCase))
            {
                return hex.ToLowerInvariant();
            }
        }

        return null;
    }

    private static bool TryValidatePeHeader(Stream stream, long fileLength, out string? error)
    {
        error = null;
        if (fileLength < 0x44)
        {
            error = "Invalid Windows PE executable (file truncated before DOS header).";
            return false;
        }

        Span<byte> dosHeader = stackalloc byte[64];
        stream.Position = 0;
        if (stream.Read(dosHeader) < 64 || dosHeader[0] != 0x4D || dosHeader[1] != 0x5A)
        {
            error = "Invalid Windows PE executable header (missing MZ signature).";
            return false;
        }

        var peOffset = BitConverter.ToInt32(dosHeader.Slice(0x3C, 4));
        if (peOffset < 0x40 || peOffset > fileLength - 4)
        {
            error = "Invalid Windows PE executable (corrupt e_lfanew offset).";
            return false;
        }

        Span<byte> peSig = stackalloc byte[4];
        stream.Position = peOffset;
        if (stream.Read(peSig) < 4 || peSig[0] != 0x50 || peSig[1] != 0x45 || peSig[2] != 0x00 || peSig[3] != 0x00)
        {
            error = "Invalid Windows PE executable (missing PE\\0\\0 NT signature).";
            return false;
        }

        return true;
    }

    private static bool IsHex64(string text)
    {
        if (text.Length != 64)
        {
            return false;
        }

        foreach (var ch in text)
        {
            if (!Uri.IsHexDigit(ch))
            {
                return false;
            }
        }

        return true;
    }
}
