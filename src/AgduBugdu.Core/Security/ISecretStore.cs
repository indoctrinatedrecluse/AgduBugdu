using System;

namespace AgduBugdu.Core.Security;

/// <summary>
/// Cross-platform OS-backed secret storage abstraction (DPAPI on Windows, Keychain on macOS, libsecret/encrypted vault on Linux).
/// </summary>
public interface ISecretStore
{
    bool SetSecret(string referenceKey, string secretValue);
    string? GetSecret(string referenceKey);
    bool DeleteSecret(string referenceKey);
}

public static class SecretReferenceHelper
{
    public const string Prefix = "keyring:";
    public const string AiApiKeyReference = "keyring:AgduBugdu/AiApiKey";

    public static bool IsSecretReference(string? value)
        => !string.IsNullOrWhiteSpace(value) &&
           value.TrimStart().StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);

    public static string ExtractKeyName(string referenceOrName)
    {
        if (string.IsNullOrWhiteSpace(referenceOrName))
            return string.Empty;

        string trimmed = referenceOrName.Trim();
        return trimmed.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)
            ? trimmed.Substring(Prefix.Length)
            : trimmed;
    }

    public static string ResolveIfReference(ISecretStore? store, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        if (!IsSecretReference(value))
            return value;

        return store?.GetSecret(value) ?? string.Empty;
    }
}
