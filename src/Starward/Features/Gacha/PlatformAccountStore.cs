using Dapper;
using Starward.Features.Database;
using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Starward.Features.Gacha;

/// <summary>
/// DPAPI-encrypted local credential store for third-party official web logins
/// (e.g., Hypergryph CN shared by Arknights + Endfield CN, Gryphline Global for Endfield Global).
/// Uses an idempotent SQLite table without modifying upstream PRAGMA USER_VERSION.
/// </summary>
internal static class PlatformAccountStore
{
    private static bool _initialized;
    private static readonly Lock _initLock = new();

    private static void EnsureInitialized()
    {
        if (_initialized)
        {
            return;
        }
        lock (_initLock)
        {
            if (_initialized)
            {
                return;
            }
            using var dapper = DatabaseService.CreateConnection();
            dapper.Execute("""
                CREATE TABLE IF NOT EXISTS PlatformAccountCredential
                (
                    PublisherKey   TEXT PRIMARY KEY,
                    Channel        TEXT NOT NULL DEFAULT 'official',
                    EncryptedToken TEXT NOT NULL,
                    UpdatedAt      TEXT NOT NULL
                );
                """);
            _initialized = true;
        }
    }

    public static string? GetToken(string publisherKey)
    {
        if (string.IsNullOrWhiteSpace(publisherKey))
        {
            return null;
        }
        EnsureInitialized();
        try
        {
            using var dapper = DatabaseService.CreateConnection();
            string? encrypted = dapper.QueryFirstOrDefault<string>(
                "SELECT EncryptedToken FROM PlatformAccountCredential WHERE PublisherKey = @PublisherKey LIMIT 1;",
                new { PublisherKey = publisherKey });
            if (string.IsNullOrWhiteSpace(encrypted))
            {
                return null;
            }
            return Unprotect(encrypted);
        }
        catch
        {
            return null;
        }
    }

    public static void SaveToken(string publisherKey, string channel, string plainTokenPayload)
    {
        if (string.IsNullOrWhiteSpace(publisherKey) || string.IsNullOrWhiteSpace(plainTokenPayload))
        {
            return;
        }
        EnsureInitialized();
        string encrypted = Protect(plainTokenPayload);
        using var dapper = DatabaseService.CreateConnection();
        dapper.Execute("""
            INSERT OR REPLACE INTO PlatformAccountCredential (PublisherKey, Channel, EncryptedToken, UpdatedAt)
            VALUES (@PublisherKey, @Channel, @EncryptedToken, @UpdatedAt);
            """,
            new
            {
                PublisherKey = publisherKey,
                Channel = string.IsNullOrWhiteSpace(channel) ? "official" : channel,
                EncryptedToken = encrypted,
                UpdatedAt = DateTime.UtcNow.ToString("O"),
            });
    }

    public static void DeleteToken(string publisherKey)
    {
        if (string.IsNullOrWhiteSpace(publisherKey))
        {
            return;
        }
        EnsureInitialized();
        using var dapper = DatabaseService.CreateConnection();
        dapper.Execute(
            "DELETE FROM PlatformAccountCredential WHERE PublisherKey = @PublisherKey;",
            new { PublisherKey = publisherKey });
    }

    private static string Protect(string plainText)
    {
        byte[] plainBytes = Encoding.UTF8.GetBytes(plainText);
        DATA_BLOB inBlob = default;
        DATA_BLOB outBlob = default;
        try
        {
            inBlob.cbData = plainBytes.Length;
            inBlob.pbData = Marshal.AllocHGlobal(plainBytes.Length);
            Marshal.Copy(plainBytes, 0, inBlob.pbData, plainBytes.Length);

            if (!CryptProtectData(ref inBlob, null, nint.Zero, nint.Zero, nint.Zero, CRYPTPROTECT_UI_FORBIDDEN, out outBlob))
            {
                throw new InvalidOperationException($"DPAPI CryptProtectData failed (error {Marshal.GetLastWin32Error()}).");
            }

            byte[] cipherBytes = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, cipherBytes, 0, outBlob.cbData);
            return Convert.ToBase64String(cipherBytes);
        }
        finally
        {
            if (inBlob.pbData != nint.Zero)
            {
                Marshal.FreeHGlobal(inBlob.pbData);
            }
            if (outBlob.pbData != nint.Zero)
            {
                LocalFree(outBlob.pbData);
            }
        }
    }

    private static string? Unprotect(string base64Cipher)
    {
        byte[] cipherBytes = Convert.FromBase64String(base64Cipher);
        DATA_BLOB inBlob = default;
        DATA_BLOB outBlob = default;
        try
        {
            inBlob.cbData = cipherBytes.Length;
            inBlob.pbData = Marshal.AllocHGlobal(cipherBytes.Length);
            Marshal.Copy(cipherBytes, 0, inBlob.pbData, cipherBytes.Length);

            if (!CryptUnprotectData(ref inBlob, nint.Zero, nint.Zero, nint.Zero, nint.Zero, CRYPTPROTECT_UI_FORBIDDEN, out outBlob))
            {
                return null;
            }

            byte[] plainBytes = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, plainBytes, 0, outBlob.cbData);
            return Encoding.UTF8.GetString(plainBytes);
        }
        finally
        {
            if (inBlob.pbData != nint.Zero)
            {
                Marshal.FreeHGlobal(inBlob.pbData);
            }
            if (outBlob.pbData != nint.Zero)
            {
                LocalFree(outBlob.pbData);
            }
        }
    }

    private const int CRYPTPROTECT_UI_FORBIDDEN = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB
    {
        public int cbData;
        public nint pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DATA_BLOB pDataIn,
        string? szDataDescr,
        nint pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        int dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DATA_BLOB pDataIn,
        nint ppszDataDescr,
        nint pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        int dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint LocalFree(nint hMem);
}
