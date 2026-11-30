using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using AgduBugdu.Core.Security;

namespace AgduBugdu.Infrastructure.Security;

/// <summary>
/// OS-integrated secret store:
/// - Windows: DPAPI (DataProtectionScope.CurrentUser) persisted in %LOCALAPPDATA%\AgduBugdu\secrets\
/// - macOS: Keychain (`security -i`) without passing secret values on process command lines
/// - Linux: `secret-tool` (libsecret) via stdin when available, falling back to AES-256-GCM encrypted user-only (0600) vault
/// </summary>
public sealed class OsSecretStore : ISecretStore
{
    private static readonly byte[] DpapiEntropy = Encoding.UTF8.GetBytes("AgduBugdu.SecretStore.v1");
    private const string ServiceName = "AgduBugdu";
    private readonly string _secretsDirectory;
    private readonly bool _allowOsCliStores;

    public OsSecretStore(string? customSecretsDirectory = null, bool? allowOsCliStores = null)
    {
        if (!string.IsNullOrWhiteSpace(customSecretsDirectory))
        {
            _secretsDirectory = customSecretsDirectory;
            _allowOsCliStores = allowOsCliStores ?? false;
        }
        else
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            _secretsDirectory = Path.Combine(appData, "AgduBugdu", "secrets");
            _allowOsCliStores = allowOsCliStores ?? true;
        }
    }

    public bool SetSecret(string referenceKey, string secretValue)
    {
        string key = SecretReferenceHelper.ExtractKeyName(referenceKey);
        if (string.IsNullOrWhiteSpace(key))
            return false;

        if (string.IsNullOrEmpty(secretValue))
            return DeleteSecret(referenceKey);

        try
        {
            if (OperatingSystem.IsWindows())
            {
                return WriteDpapiSecret(key, secretValue);
            }

            if (OperatingSystem.IsMacOS() && _allowOsCliStores && TryMacKeychainSet(key, secretValue))
            {
                return true;
            }

            if (OperatingSystem.IsLinux() && _allowOsCliStores && TryLinuxSecretToolSet(key, secretValue))
            {
                return true;
            }

            return WriteEncryptedVaultSecret(key, secretValue);
        }
        catch (Exception ex)
        {
            Trace.TraceError($"[OsSecretStore] Failed to store secret '{key}': {ex.Message}");
            return false;
        }
    }

    public string? GetSecret(string referenceKey)
    {
        string key = SecretReferenceHelper.ExtractKeyName(referenceKey);
        if (string.IsNullOrWhiteSpace(key))
            return null;

        try
        {
            if (OperatingSystem.IsWindows())
            {
                return ReadDpapiSecret(key);
            }

            if (OperatingSystem.IsMacOS() && _allowOsCliStores)
            {
                string? macVal = TryMacKeychainGet(key);
                if (macVal != null) return macVal;
            }

            if (OperatingSystem.IsLinux() && _allowOsCliStores)
            {
                string? linuxVal = TryLinuxSecretToolGet(key);
                if (linuxVal != null) return linuxVal;
            }

            return ReadEncryptedVaultSecret(key);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[OsSecretStore] Failed to read secret '{key}': {ex.Message}");
            return null;
        }
    }

    public bool DeleteSecret(string referenceKey)
    {
        string key = SecretReferenceHelper.ExtractKeyName(referenceKey);
        if (string.IsNullOrWhiteSpace(key))
            return false;

        bool removedAny = false;
        try
        {
            if (OperatingSystem.IsMacOS() && _allowOsCliStores)
            {
                removedAny |= TryMacKeychainDelete(key);
            }

            if (OperatingSystem.IsLinux() && _allowOsCliStores)
            {
                removedAny |= TryLinuxSecretToolDelete(key);
            }

            string dpapiPath = GetSecretFilePath(key, ".dpapi");
            if (File.Exists(dpapiPath))
            {
                File.Delete(dpapiPath);
                removedAny = true;
            }

            string vaultPath = GetSecretFilePath(key, ".vault");
            if (File.Exists(vaultPath))
            {
                File.Delete(vaultPath);
                removedAny = true;
            }
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[OsSecretStore] Failed to delete secret '{key}': {ex.Message}");
        }

        return removedAny;
    }

    private bool WriteDpapiSecret(string key, string secretValue)
    {
        if (!OperatingSystem.IsWindows())
            return false;

        Directory.CreateDirectory(_secretsDirectory);
        byte[] plainBytes = Encoding.UTF8.GetBytes(secretValue);
        byte[] protectedBytes = ProtectedData.Protect(plainBytes, DpapiEntropy, DataProtectionScope.CurrentUser);
        Array.Clear(plainBytes, 0, plainBytes.Length);

        string path = GetSecretFilePath(key, ".dpapi");
        File.WriteAllText(path, Convert.ToBase64String(protectedBytes), Encoding.UTF8);
        return true;
    }

    private string? ReadDpapiSecret(string key)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        string path = GetSecretFilePath(key, ".dpapi");
        if (!File.Exists(path))
            return null;

        string base64 = File.ReadAllText(path, Encoding.UTF8).Trim();
        byte[] protectedBytes = Convert.FromBase64String(base64);
        byte[] plainBytes = ProtectedData.Unprotect(protectedBytes, DpapiEntropy, DataProtectionScope.CurrentUser);
        try
        {
            return Encoding.UTF8.GetString(plainBytes);
        }
        finally
        {
            Array.Clear(plainBytes, 0, plainBytes.Length);
        }
    }

    private bool WriteEncryptedVaultSecret(string key, string secretValue)
    {
        Directory.CreateDirectory(_secretsDirectory);
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        byte[] nonce = RandomNumberGenerator.GetBytes(AesGcm.NonceByteSizes.MaxSize);
        byte[] plainBytes = Encoding.UTF8.GetBytes(secretValue);
        byte[] cipherBytes = new byte[plainBytes.Length];
        byte[] tag = new byte[AesGcm.TagByteSizes.MaxSize];

        byte[] derivedKey = DeriveMachineUserKey(salt);
        try
        {
            using var aes = new AesGcm(derivedKey, AesGcm.TagByteSizes.MaxSize);
            aes.Encrypt(nonce, plainBytes, cipherBytes, tag, Encoding.UTF8.GetBytes(key));
        }
        finally
        {
            Array.Clear(derivedKey, 0, derivedKey.Length);
            Array.Clear(plainBytes, 0, plainBytes.Length);
        }

        // Format: salt(16) + nonce(12) + tag(16) + ciphertext
        byte[] payload = new byte[salt.Length + nonce.Length + tag.Length + cipherBytes.Length];
        Buffer.BlockCopy(salt, 0, payload, 0, salt.Length);
        Buffer.BlockCopy(nonce, 0, payload, salt.Length, nonce.Length);
        Buffer.BlockCopy(tag, 0, payload, salt.Length + nonce.Length, tag.Length);
        Buffer.BlockCopy(cipherBytes, 0, payload, salt.Length + nonce.Length + tag.Length, cipherBytes.Length);

        string path = GetSecretFilePath(key, ".vault");
        File.WriteAllBytes(path, payload);

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        return true;
    }

    private string? ReadEncryptedVaultSecret(string key)
    {
        string path = GetSecretFilePath(key, ".vault");
        if (!File.Exists(path))
            return null;

        byte[] payload = File.ReadAllBytes(path);
        const int saltLen = 16;
        int nonceLen = AesGcm.NonceByteSizes.MaxSize;
        int tagLen = AesGcm.TagByteSizes.MaxSize;
        int headerLen = saltLen + nonceLen + tagLen;
        if (payload.Length < headerLen)
            return null;

        byte[] salt = payload[..saltLen];
        byte[] nonce = payload[saltLen..(saltLen + nonceLen)];
        byte[] tag = payload[(saltLen + nonceLen)..headerLen];
        byte[] cipherBytes = payload[headerLen..];
        byte[] plainBytes = new byte[cipherBytes.Length];

        byte[] derivedKey = DeriveMachineUserKey(salt);
        try
        {
            using var aes = new AesGcm(derivedKey, tagLen);
            aes.Decrypt(nonce, cipherBytes, tag, plainBytes, Encoding.UTF8.GetBytes(key));
            return Encoding.UTF8.GetString(plainBytes);
        }
        finally
        {
            Array.Clear(derivedKey, 0, derivedKey.Length);
            Array.Clear(plainBytes, 0, plainBytes.Length);
        }
    }

    private static byte[] DeriveMachineUserKey(byte[] salt)
    {
        string machineId = Environment.MachineName;
        if (OperatingSystem.IsLinux() && File.Exists("/etc/machine-id"))
        {
            try { machineId = File.ReadAllText("/etc/machine-id").Trim(); } catch { }
        }

        string ikm = $"{ServiceName}|{Environment.UserName}|{machineId}|{Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)}";
        return Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(ikm), salt, 100_000, HashAlgorithmName.SHA256, 32);
    }

    private string GetSecretFilePath(string key, string extension)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        string fileName = Convert.ToHexString(hash).ToLowerInvariant() + extension;
        return Path.Combine(_secretsDirectory, fileName);
    }

    private static bool TryMacKeychainSet(string account, string secret)
    {
        // Pass command through stdin to `security -i` so secret never appears in process args
        string escapedSecret = secret.Replace("\\", "\\\\").Replace("\"", "\\\"");
        string escapedAccount = account.Replace("\\", "\\\\").Replace("\"", "\\\"");
        string cmd = $"add-generic-password -U -a \"{escapedAccount}\" -s \"{ServiceName}\" -w \"{escapedSecret}\"\n";
        return RunCliStdin("/usr/bin/security", new[] { "-i" }, cmd, out _);
    }

    private static string? TryMacKeychainGet(string account)
    {
        var args = new[] { "find-generic-password", "-a", account, "-s", ServiceName, "-w" };
        if (RunCli("/usr/bin/security", args, out string stdout) && !string.IsNullOrEmpty(stdout))
            return stdout.TrimEnd('\r', '\n');
        return null;
    }

    private static bool TryMacKeychainDelete(string account)
        => RunCli("/usr/bin/security", new[] { "delete-generic-password", "-a", account, "-s", ServiceName }, out _);

    private static bool TryLinuxSecretToolSet(string key, string secret)
    {
        var args = new[] { "store", $"--label={ServiceName} Secret", "service", ServiceName, "key", key };
        return RunCliStdin("secret-tool", args, secret, out _);
    }

    private static string? TryLinuxSecretToolGet(string key)
    {
        if (RunCli("secret-tool", new[] { "lookup", "service", ServiceName, "key", key }, out string stdout) &&
            !string.IsNullOrEmpty(stdout))
        {
            return stdout.TrimEnd('\r', '\n');
        }
        return null;
    }

    private static bool TryLinuxSecretToolDelete(string key)
        => RunCli("secret-tool", new[] { "clear", "service", ServiceName, "key", key }, out _);

    private static bool RunCli(string fileName, string[] args, out string stdout)
        => RunCliStdin(fileName, args, null, out stdout);

    private static bool RunCliStdin(string fileName, string[] args, string? stdinText, out string stdout)
    {
        stdout = string.Empty;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                RedirectStandardInput = stdinText != null,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var a in args) psi.ArgumentList.Add(a);

            using var proc = Process.Start(psi);
            if (proc == null) return false;

            if (stdinText != null)
            {
                proc.StandardInput.Write(stdinText);
                proc.StandardInput.Close();
            }

            stdout = proc.StandardOutput.ReadToEnd();
            if (!proc.WaitForExit(4000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return false;
            }
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }
}
