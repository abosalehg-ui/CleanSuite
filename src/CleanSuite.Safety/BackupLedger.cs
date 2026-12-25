using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace CleanSuite.Safety;

public enum BackupTrust
{
    /// <summary>Written by CleanSuite and unchanged since (SHA-256 matches the ledger).</summary>
    Verified,
    /// <summary>Written by CleanSuite but changed afterwards.</summary>
    Modified,
    /// <summary>Not written by CleanSuite (the original program's backups, or a file placed in the folder).</summary>
    Unknown,
}

/// <summary>
/// Record of the backups CleanSuite writes (zip and .reg), one line per file with its SHA-256, in "ledger.tsv" next to the
/// backups (normally %LocalAppData%\CleanSuite\Backups). The Restore page uses it to tell its own untouched backups from
/// anything else in the backup folders, warns before restoring the rest, and refuses some destinations for them.
/// Every line ends with an HMAC made with a random key that Windows (DPAPI) encrypts for this user, in "ledger.key" next to it:
/// a program that can only write files into the folder cannot add a line that vouches for its own backup. Lines without a valid
/// HMAC (also those of version 1.1 and earlier) count as not there. A program that already runs as this user can ask Windows for
/// the key; the ledger is no protection against that.
/// </summary>
public static class BackupLedger
{
    public const string FileName = "ledger.tsv";
    public const string KeyFileName = "ledger.key";

    /// <summary>Journal reason when a backup could not be added to the ledger.</summary>
    public const string NotRecorded = "backup written but not recorded in the ledger; it will be treated as not made by CleanSuite";

    private static string LedgerFor(string backupPath) => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(backupPath))!, FileName);

    /// <returns>False when the backup could not be recorded (it will then count as <see cref="BackupTrust.Unknown"/>).</returns>
    public static bool Record(string backupPath, string? ledgerPath = null)
    {
        if (!File.Exists(backupPath) || Hash(backupPath) is not { } hash) return false;
        ledgerPath ??= LedgerFor(backupPath);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ledgerPath)!);
            if (Key(ledgerPath, create: true) is not { } key) return false;
            var text = hash + "\t" + Path.GetFullPath(backupPath) + "\t" + DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
            File.AppendAllText(ledgerPath, text + "\t" + Mac(key, text) + Environment.NewLine, Encoding.UTF8);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    public static BackupTrust Status(string backupPath, string? ledgerPath = null)
    {
        string full;
        try { full = Path.GetFullPath(backupPath); ledgerPath ??= LedgerFor(full); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return BackupTrust.Unknown; }
        string? recorded = null;
        try
        {
            if (!File.Exists(ledgerPath)) return BackupTrust.Unknown;
            if (Key(ledgerPath, create: false) is not { } key) return BackupTrust.Unknown;
            foreach (var line in File.ReadLines(ledgerPath))
            {
                var parts = line.Split('\t');
                if (parts.Length == 4 && parts[1].Equals(full, StringComparison.OrdinalIgnoreCase) && Signed(key, line[..line.LastIndexOf('\t')], parts[3]))
                    recorded = parts[0];                                                       // the last line wins
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return BackupTrust.Unknown; }
        if (recorded == null) return BackupTrust.Unknown;
        return string.Equals(Hash(full), recorded, StringComparison.OrdinalIgnoreCase) ? BackupTrust.Verified : BackupTrust.Modified;
    }

    private static string Mac(byte[] key, string text) => Convert.ToHexString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(text)));

    private static bool Signed(byte[] key, string text, string mac) =>
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Mac(key, text)), Encoding.ASCII.GetBytes(mac));

    /// <summary>
    /// The key next to the ledger; null when there is none (or it cannot be decrypted: another user's, or damaged). With
    /// <paramref name="create"/> a new one is written then, so backups made from now on are recognised again.
    /// </summary>
    private static byte[]? Key(string ledgerPath, bool create)
    {
        var file = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(ledgerPath))!, KeyFileName);
        if (File.Exists(file) && UserSecret.Unprotect(File.ReadAllBytes(file)) is { Length: 32 } known) return known;
        if (!create) return null;
        var key = RandomNumberGenerator.GetBytes(32);
        if (UserSecret.Protect(key) is not { } secret) return null;
        File.WriteAllBytes(file, secret);
        return key;
    }

    private static string? Hash(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
            return Convert.ToHexString(SHA256.HashData(fs));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }
}
