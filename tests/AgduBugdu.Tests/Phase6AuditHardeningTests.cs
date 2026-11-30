using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using AgduBugdu.App.Controllers;
using AgduBugdu.App.ViewModels;
using AgduBugdu.Core.Ai;
using AgduBugdu.Core.Folding;
using AgduBugdu.Core.Git;
using AgduBugdu.Core.Security;
using AgduBugdu.Core.Settings;
using AgduBugdu.Core.Symbols;
using AgduBugdu.Core.Updates;
using AgduBugdu.Infrastructure.Http;
using AgduBugdu.Infrastructure.Lsp;
using AgduBugdu.Infrastructure.Security;
using AgduBugdu.Infrastructure.Settings;
using AgduBugdu.Infrastructure.Updates;
using Xunit;

namespace AgduBugdu.Tests;

public class Phase6AuditHardeningTests : IDisposable
{
    private readonly string _tempRoot;

    public Phase6AuditHardeningTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"agdubugdu_audit_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // Ignore temp cleanup contention
        }
    }

    [Fact]
    public void OsSecretStore_RoundTripsWithoutPlaintextOnDisk()
    {
        var secretsDir = Path.Combine(_tempRoot, "secrets");
        var store = new OsSecretStore(secretsDir, allowOsCliStores: false);

        const string refKey = SecretReferenceHelper.AiApiKeyReference;
        const string secret = "sk-live-secret-9876543210";

        Assert.True(store.SetSecret(refKey, secret));
        Assert.Equal(secret, store.GetSecret(refKey));

        var files = Directory.GetFiles(secretsDir);
        Assert.NotEmpty(files);
        foreach (var file in files)
        {
            string raw = File.ReadAllText(file);
            Assert.DoesNotContain(secret, raw, StringComparison.Ordinal);
        }

        Assert.True(store.DeleteSecret(refKey));
        Assert.Null(store.GetSecret(refKey));
    }

    [Fact]
    public void SettingsService_EncryptsApiKeyOnSave_AndClearsOnDelete()
    {
        string settingsPath = Path.Combine(_tempRoot, "settings.json");
        var service = new SettingsService(settingsPath);

        const string secret = "sk-super-secret-token-4242";
        var updated = new AppSettings
        {
            Ai = new AiSettings
            {
                Provider = AiProviderKind.OpenAi,
                ModelName = "gpt-4o",
                ApiKey = secret
            }
        };

        service.SaveSettings(updated);

        string jsonOnDisk = File.ReadAllText(settingsPath);
        Assert.DoesNotContain(secret, jsonOnDisk, StringComparison.Ordinal);
        Assert.Contains(SecretReferenceHelper.AiApiKeyReference, jsonOnDisk, StringComparison.Ordinal);
        Assert.Equal(SecretReferenceHelper.AiApiKeyReference, service.CurrentSettings.Ai.ApiKey);
        Assert.Equal(secret, service.GetResolvedAiSettings().ApiKey);

        // Fresh instance reads reference and resolves secret transparently
        var reloaded = new SettingsService(settingsPath);
        Assert.Equal(SecretReferenceHelper.AiApiKeyReference, reloaded.CurrentSettings.Ai.ApiKey);
        Assert.Equal(secret, reloaded.GetResolvedAiSettings().ApiKey);

        // Clearing API key removes it from store as well
        updated.Ai.ApiKey = string.Empty;
        reloaded.SaveSettings(updated);
        Assert.Equal(string.Empty, reloaded.GetResolvedAiSettings().ApiKey);
    }

    [Fact]
    public void SettingsService_MigratesLegacyPlaintextApiKeyOnLoad()
    {
        string settingsPath = Path.Combine(_tempRoot, "legacy_settings.json");
        const string legacySecret = "sk-legacy-plaintext-migrated-777";

        string legacyJson = $$"""
        {
          "Ai": {
            "Provider": 1,
            "ModelName": "gpt-4o",
            "ApiKey": "{{legacySecret}}"
          }
        }
        """;
        File.WriteAllText(settingsPath, legacyJson);

        var service = new SettingsService(settingsPath);

        Assert.Equal(SecretReferenceHelper.AiApiKeyReference, service.CurrentSettings.Ai.ApiKey);
        Assert.Equal(legacySecret, service.GetResolvedAiSettings().ApiKey);

        string rewrittenJson = File.ReadAllText(settingsPath);
        Assert.DoesNotContain(legacySecret, rewrittenJson, StringComparison.Ordinal);
        Assert.Contains(SecretReferenceHelper.AiApiKeyReference, rewrittenJson, StringComparison.Ordinal);
    }

    [Fact]
    public void SettingsService_PersistenceFailure_RaisesErrorEvent()
    {
        // Point settings path at an existing directory so File.WriteAllText fails deterministically
        string blockingDir = Path.Combine(_tempRoot, "not_a_file");
        Directory.CreateDirectory(blockingDir);

        var service = new SettingsService(Path.Combine(_tempRoot, "ok.json"));
        string badSettingsPath = Path.Combine(_tempRoot, "bad");
        Directory.CreateDirectory(badSettingsPath);

        var failingService = new SettingsService(badSettingsPath);
        string? observedError = null;
        failingService.PersistenceErrorOccurred += (_, msg) => observedError = msg;

        failingService.SaveSettings(new AppSettings());

        Assert.False(string.IsNullOrWhiteSpace(observedError));
    }

    [Fact]
    public void CommandLineTokenizer_HandlesSpacesQuotesAndEscapes()
    {
        var tokens = CommandLineTokenizer.Tokenize(
            "--stdio \"C:\\Program Files\\My LSP\\server.exe\" '--config=a b' \"--label=\\\"hi\\\"\"");

        Assert.Equal(4, tokens.Count);
        Assert.Equal("--stdio", tokens[0]);
        Assert.Equal(@"C:\Program Files\My LSP\server.exe", tokens[1]);
        Assert.Equal("--config=a b", tokens[2]);
        Assert.Equal("--label=\"hi\"", tokens[3]);
    }

    [Theory]
    [InlineData("MyTests.Suite.Works_Correctly", true)]
    [InlineData("Namespace.Class+Nested.TestMethod(x)", true)]
    [InlineData("Test; rm -rf /", false)]
    [InlineData("Test\" & calc.exe", false)]
    [InlineData("Test | whoami", false)]
    [InlineData("Test\ncalc", false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    public void CodeLensController_IsValidTestName_EnforcesAllowlist(string candidate, bool expectedValid)
    {
        Assert.Equal(expectedValid, CodeLensController.IsValidTestName(candidate));
    }

    [Theory]
    [InlineData("https://github.com/indoctrinatedrecluse/AgduBugdu/releases", true)]
    [InlineData("HTTPS://example.com/docs", true)]
    [InlineData("http://example.com", false)]
    [InlineData("file:///C:/Windows/System32/cmd.exe", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("cmd://calc", false)]
    [InlineData("", false)]
    public void UrlSecurityHelper_ValidatesHttpsOnly(string url, bool expected)
    {
        Assert.Equal(expected, UrlSecurityHelper.IsSafeHttpsUrl(url));
        Assert.Equal(expected, AboutModalViewModel.IsHttpsUrl(url));
    }

    [Fact]
    public async Task GitHubUpdateService_RejectsNonHttpsDownloadUrl()
    {
        var updater = new GitHubUpdateService();
        var info = new UpdateCheckResult
        {
            DownloadUrl = "http://insecure.example.com/setup.exe",
            AssetFileName = "..\\..\\evil.exe"
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => updater.DownloadUpdateAsync(info));
    }

    [Fact]
    public void StaticRegexFieldsAcrossCoreEngines_AllDefineMatchTimeouts()
    {
        Type[] typesToCheck =
        {
            typeof(CodeLensEngine),
            typeof(CodeSymbolParser),
            typeof(CodeFoldingEngine),
            typeof(GitService)
        };

        foreach (var type in typesToCheck)
        {
            var regexFields = type
                .GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                .Where(f => f.FieldType == typeof(Regex))
                .ToList();

            Assert.NotEmpty(regexFields);
            foreach (var field in regexFields)
            {
                var rx = Assert.IsType<Regex>(field.GetValue(null));
                Assert.NotEqual(Regex.InfiniteMatchTimeout, rx.MatchTimeout);
                Assert.True(rx.MatchTimeout <= TimeSpan.FromSeconds(5),
                    $"{type.Name}.{field.Name} timeout {rx.MatchTimeout} exceeds safe limit.");
            }
        }
    }

    [Fact]
    public void SharedHttpClients_And_MainViewModel_ControllersWorkCleanly()
    {
        Assert.Same(SharedHttpClients.LicenseHttpClient, SharedHttpClients.LicenseHttpClient);
        Assert.Equal(TimeSpan.FromSeconds(15), SharedHttpClients.LicenseHttpClient.Timeout);

        using var vm = new MainViewModel();
        vm.ApplySettingsToEnvironment();
        vm.SaveCurrentSession();
        vm.RefreshRecentItems();
        Assert.NotNull(vm.DockFactory);
    }
}
