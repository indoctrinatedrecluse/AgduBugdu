using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using AgduBugdu.Core.Ai;
using AgduBugdu.Core.Security;
using AgduBugdu.Core.Settings;
using AgduBugdu.Infrastructure.Security;

namespace AgduBugdu.Infrastructure.Settings;

public class SettingsService : ISettingsService
{
    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly string _settingsFilePath;
    private readonly ISecretStore _secretStore;
    private readonly object _lock = new();
    private AppSettings _currentSettings;

    public event EventHandler<AppSettings>? SettingsChanged;
    public event EventHandler<string>? PersistenceErrorOccurred;

    public AppSettings CurrentSettings => _currentSettings;

    public SettingsService(string? customFilePath = null, ISecretStore? secretStore = null)
    {
        if (!string.IsNullOrEmpty(customFilePath))
        {
            _settingsFilePath = customFilePath;
            string parentDir = Path.GetDirectoryName(customFilePath) ?? Path.GetTempPath();
            string isolatedSecretsDir = Path.Combine(parentDir, $".secrets_{Path.GetFileNameWithoutExtension(customFilePath)}");
            _secretStore = secretStore ?? new OsSecretStore(isolatedSecretsDir, allowOsCliStores: false);
        }
        else
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string folder = Path.Combine(appData, "AgduBugdu");
            Directory.CreateDirectory(folder);
            _settingsFilePath = Path.Combine(folder, "settings.json");
            _secretStore = secretStore ?? new OsSecretStore();
        }

        _currentSettings = LoadSettings();
    }

    public AppSettings LoadSettings()
    {
        lock (_lock)
        {
            try
            {
                if (!File.Exists(_settingsFilePath))
                {
                    _currentSettings = new AppSettings();
                    return _currentSettings;
                }

                string json = File.ReadAllText(_settingsFilePath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, ReadOptions);

                if (loaded != null)
                {
                    SanitizeSettings(loaded);

                    // Migrate legacy plaintext API key from JSON into the OS secret store
                    if (!string.IsNullOrWhiteSpace(loaded.Ai.ApiKey) &&
                        !SecretReferenceHelper.IsSecretReference(loaded.Ai.ApiKey))
                    {
                        if (_secretStore.SetSecret(SecretReferenceHelper.AiApiKeyReference, loaded.Ai.ApiKey))
                        {
                            loaded.Ai.ApiKey = SecretReferenceHelper.AiApiKeyReference;
                            TryWriteSettingsFile(loaded);
                        }
                        else
                        {
                            ReportError($"Failed to migrate plaintext API key to OS secret store while loading '{_settingsFilePath}'.");
                        }
                    }

                    _currentSettings = loaded;
                    return _currentSettings;
                }
            }
            catch (Exception ex)
            {
                ReportError($"Failed to load settings from '{_settingsFilePath}': {ex.Message}");
            }

            _currentSettings = new AppSettings();
            return _currentSettings;
        }
    }

    public void SaveSettings(AppSettings? settings = null)
    {
        lock (_lock)
        {
            try
            {
                var candidate = (settings ?? _currentSettings).Clone();
                SanitizeSettings(candidate);
                candidate.LastModifiedUtc = DateTime.UtcNow;

                // Protect API key in OS secret store and persist only the keyring reference in JSON
                if (string.IsNullOrWhiteSpace(candidate.Ai.ApiKey))
                {
                    _secretStore.DeleteSecret(SecretReferenceHelper.AiApiKeyReference);
                    candidate.Ai.ApiKey = string.Empty;
                }
                else if (!SecretReferenceHelper.IsSecretReference(candidate.Ai.ApiKey))
                {
                    if (_secretStore.SetSecret(SecretReferenceHelper.AiApiKeyReference, candidate.Ai.ApiKey))
                    {
                        candidate.Ai.ApiKey = SecretReferenceHelper.AiApiKeyReference;
                    }
                    else
                    {
                        // Never persist plaintext API keys to settings.json on store failure
                        candidate.Ai.ApiKey = string.Empty;
                        ReportError("Failed to store AI API key in OS secret store; key was omitted from settings.json.");
                    }
                }

                _currentSettings = candidate;
                WriteSettingsFile(_currentSettings);
            }
            catch (Exception ex)
            {
                ReportError($"Failed to save settings to '{_settingsFilePath}': {ex.Message}");
            }
        }

        SettingsChanged?.Invoke(this, _currentSettings);
    }

    public void ResetToDefaults()
    {
        var defaults = new AppSettings();
        SaveSettings(defaults);
    }

    public AiSettings GetResolvedAiSettings()
    {
        lock (_lock)
        {
            var resolved = _currentSettings.Ai.Clone();
            resolved.ApiKey = ResolveSecret(resolved.ApiKey);
            return resolved;
        }
    }

    public string ResolveSecret(string? valueOrReference)
        => SecretReferenceHelper.ResolveIfReference(_secretStore, valueOrReference);

    private void WriteSettingsFile(AppSettings settings)
    {
        var dir = Path.GetDirectoryName(_settingsFilePath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string json = JsonSerializer.Serialize(settings, WriteOptions);
        File.WriteAllText(_settingsFilePath, json);
    }

    private void TryWriteSettingsFile(AppSettings settings)
    {
        try
        {
            WriteSettingsFile(settings);
        }
        catch (Exception ex)
        {
            ReportError($"Failed to rewrite migrated settings file '{_settingsFilePath}': {ex.Message}");
        }
    }

    private void ReportError(string message)
    {
        Trace.TraceError($"[SettingsService] {message}");
        PersistenceErrorOccurred?.Invoke(this, message);
    }

    private static void SanitizeSettings(AppSettings settings)
    {
        // Clamp Editor settings
        if (settings.Editor.FontSize < 8.0) settings.Editor.FontSize = 8.0;
        if (settings.Editor.FontSize > 48.0) settings.Editor.FontSize = 48.0;

        if (settings.Editor.TabSize < 1) settings.Editor.TabSize = 1;
        if (settings.Editor.TabSize > 16) settings.Editor.TabSize = 16;

        if (string.IsNullOrWhiteSpace(settings.Editor.FontFamily))
            settings.Editor.FontFamily = "Cascadia Code, Consolas, Courier New, monospace";

        // Clamp Git settings
        if (settings.Git.AutoFetchIntervalMinutes < 0) settings.Git.AutoFetchIntervalMinutes = 0;
        if (settings.Git.AutoFetchIntervalMinutes > 1440) settings.Git.AutoFetchIntervalMinutes = 1440;

        if (string.IsNullOrWhiteSpace(settings.Git.DefaultBranchName))
            settings.Git.DefaultBranchName = "master";

        // Terminal
        if (string.IsNullOrWhiteSpace(settings.Terminal.ShellProgram))
            settings.Terminal.ShellProgram = OperatingSystem.IsWindows() ? "powershell.exe" : "bash";

        // Theme
        if (string.IsNullOrWhiteSpace(settings.Theme.AccentColorHex))
            settings.Theme.AccentColorHex = "#8B5CF6";
    }
}
