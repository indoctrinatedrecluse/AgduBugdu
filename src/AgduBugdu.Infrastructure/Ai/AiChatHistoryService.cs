using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using AgduBugdu.Core.Ai;

namespace AgduBugdu.Infrastructure.Ai;

/// <summary>
/// Persists workspace-isolated AI &amp; Antigravity chat sessions under:
/// %LOCALAPPDATA%\.AgduBugdu\&lt;workspace_name&gt;\Antigravity\ (or &lt;provider_model&gt;\)
/// with automatic truncation, archiving, latest-session restore, and conservative history context.
/// </summary>
public sealed class AiChatHistoryService
{
    public const int DefaultMaxHistoryChars = 60_000;
    public const int DefaultMaxHistoryMessages = 100;
    public const int MaxArchivedFilesPerBucket = 40;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly string _baseRoot;

    public AiChatHistoryService(string? customBaseRoot = null)
    {
        if (!string.IsNullOrWhiteSpace(customBaseRoot))
        {
            _baseRoot = customBaseRoot;
        }
        else
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            _baseRoot = Path.Combine(localAppData, ".AgduBugdu");
        }
    }

    public string GetHistoryDirectory(string? workspaceRoot, AiSettings settings)
    {
        string workspaceSegment = ResolveWorkspaceBucketName(workspaceRoot);
        string providerSegment = ResolveProviderBucketName(settings);
        return Path.Combine(_baseRoot, workspaceSegment, providerSegment);
    }

    public static string ResolveWorkspaceBucketName(string? workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot))
            return "_global";

        string trimmed = workspaceRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string name = Path.GetFileName(trimmed);
        if (string.IsNullOrWhiteSpace(name))
            name = trimmed;

        return SanitizeSegment(name, "_global");
    }

    public static string ResolveProviderBucketName(AiSettings settings)
    {
        if (settings.Provider == AiProviderKind.AntigravityAcp)
            return "Antigravity";

        string model = string.IsNullOrWhiteSpace(settings.ModelName)
            ? AiProviderCatalog.GetPreset(settings.Provider).DefaultModel
            : settings.ModelName.Trim();

        return SanitizeSegment($"{settings.Provider}_{model}", settings.Provider.ToString());
    }

    public string? SaveSession(
        string? workspaceRoot,
        AiSettings settings,
        string sessionId,
        IReadOnlyList<AiChatMessage> messages,
        bool isArchived = false)
    {
        if (messages == null || messages.Count == 0)
            return null;

        try
        {
            string dir = GetHistoryDirectory(workspaceRoot, settings);
            Directory.CreateDirectory(dir);

            string safeId = SanitizeSegment(sessionId, Guid.NewGuid().ToString("N"));
            string path = Path.Combine(dir, $"{safeId}.json");

            var bounded = TruncateIfOversized(messages, DefaultMaxHistoryChars, DefaultMaxHistoryMessages);
            var existingCreated = File.Exists(path) ? File.GetCreationTimeUtc(path) : DateTime.UtcNow;

            var model = new PersistedChatSession
            {
                SessionId = safeId,
                Title = DeriveTitle(bounded),
                WorkspaceName = ResolveWorkspaceBucketName(workspaceRoot),
                ProviderBucket = ResolveProviderBucketName(settings),
                ModelName = settings.Provider == AiProviderKind.AntigravityAcp
                    ? "Antigravity (agy acp)"
                    : settings.ModelName,
                IsArchived = isArchived,
                CreatedAtUtc = existingCreated,
                UpdatedAtUtc = DateTime.UtcNow,
                Messages = bounded.Select(m => new PersistedChatMessage
                {
                    Role = m.Role,
                    Content = m.Content,
                    Thoughts = m.Thoughts,
                    ActionSummaryText = m.ActionSummaryText,
                    ModelBadge = m.ModelBadge,
                    TimestampUtc = m.Timestamp.ToUniversalTime()
                }).ToList()
            };

            File.WriteAllText(path, JsonSerializer.Serialize(model, JsonOptions));
            PruneOldArchives(dir);
            return path;
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[AiChatHistoryService] Failed to save session '{sessionId}': {ex.Message}");
            return null;
        }
    }

    public (string SessionId, List<AiChatMessage> Messages)? LoadLatestSession(string? workspaceRoot, AiSettings settings)
    {
        var summaries = ListSessions(workspaceRoot, settings);
        if (summaries.Count == 0)
            return null;

        return LoadSessionByPath(summaries[0].FilePath);
    }

    public (string SessionId, List<AiChatMessage> Messages)? LoadSessionByPath(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return null;

        try
        {
            string json = File.ReadAllText(filePath);
            var model = JsonSerializer.Deserialize<PersistedChatSession>(json, JsonOptions);
            if (model == null || model.Messages.Count == 0)
                return null;

            var hydrated = model.Messages.Select(m =>
            {
                var msg = new AiChatMessage
                {
                    Role = string.IsNullOrWhiteSpace(m.Role) ? "assistant" : m.Role,
                    Thoughts = m.Thoughts ?? string.Empty,
                    ActionSummaryText = m.ActionSummaryText ?? string.Empty,
                    ModelBadge = m.ModelBadge ?? string.Empty,
                    Timestamp = m.TimestampUtc.ToLocalTime(),
                    Content = m.Content ?? string.Empty
                };
                return msg;
            }).ToList();

            var bounded = TruncateIfOversized(hydrated, DefaultMaxHistoryChars, DefaultMaxHistoryMessages);
            return (model.SessionId, bounded);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[AiChatHistoryService] Failed to load session '{filePath}': {ex.Message}");
            return null;
        }
    }

    public List<AiChatSessionSummary> ListSessions(string? workspaceRoot, AiSettings settings)
    {
        var results = new List<AiChatSessionSummary>();
        string dir = GetHistoryDirectory(workspaceRoot, settings);
        if (!Directory.Exists(dir))
            return results;

        foreach (string file in Directory.EnumerateFiles(dir, "*.json"))
        {
            try
            {
                string json = File.ReadAllText(file);
                var model = JsonSerializer.Deserialize<PersistedChatSession>(json, JsonOptions);
                if (model == null || model.Messages.Count == 0) continue;

                string lastAction = model.Messages
                    .LastOrDefault(m => !string.IsNullOrWhiteSpace(m.ActionSummaryText))
                    ?.ActionSummaryText ?? string.Empty;

                results.Add(new AiChatSessionSummary
                {
                    SessionId = model.SessionId,
                    FilePath = file,
                    Title = string.IsNullOrWhiteSpace(model.Title) ? "Untitled Chat" : model.Title,
                    WorkspaceName = model.WorkspaceName,
                    ProviderBucket = model.ProviderBucket,
                    ModelName = model.ModelName,
                    MessageCount = model.Messages.Count,
                    UpdatedAtUtc = model.UpdatedAtUtc == default ? File.GetLastWriteTimeUtc(file) : model.UpdatedAtUtc,
                    LastActionSummary = lastAction
                });
            }
            catch (Exception ex)
            {
                Trace.TraceWarning($"[AiChatHistoryService] Skipping corrupt history file '{file}': {ex.Message}");
            }
        }

        return results.OrderByDescending(s => s.UpdatedAtUtc).ToList();
    }

    public bool DeleteSession(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return false;

        try
        {
            string fullTarget = Path.GetFullPath(filePath);
            string fullRoot = Path.GetFullPath(_baseRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!fullTarget.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
                return false;

            File.Delete(fullTarget);
            return true;
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[AiChatHistoryService] DeleteSession failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// If a chat exceeds maxChars or maxMessages, truncates oldest messages down to roughly HALF
    /// of the maximum allowed length so the UI and LLM context stay fast and bounded.
    /// </summary>
    public static List<AiChatMessage> TruncateIfOversized(
        IReadOnlyList<AiChatMessage> messages,
        int maxTotalChars = DefaultMaxHistoryChars,
        int maxMessages = DefaultMaxHistoryMessages)
    {
        if (messages.Count == 0)
            return new List<AiChatMessage>();

        int totalChars = messages.Sum(m => (m.Content?.Length ?? 0) + (m.Thoughts?.Length ?? 0));
        if (totalChars <= maxTotalChars && messages.Count <= maxMessages)
            return messages.ToList();

        int targetChars = Math.Max(100, maxTotalChars / 2);
        int targetCount = Math.Max(2, maxMessages / 2);

        var kept = new List<AiChatMessage>();
        int runningChars = 0;

        for (int i = messages.Count - 1; i >= 0; i--)
        {
            var m = messages[i];
            int msgLen = (m.Content?.Length ?? 0) + (m.Thoughts?.Length ?? 0);
            if (kept.Count >= targetCount || (kept.Count >= 2 && runningChars + msgLen > targetChars))
                break;

            kept.Add(m);
            runningChars += msgLen;
        }

        kept.Reverse();

        if (kept.Count < messages.Count)
        {
            int dropped = messages.Count - kept.Count;
            kept.Insert(0, new AiChatMessage
            {
                Role = "assistant",
                ModelBadge = "History Notice",
                Content = $"_Truncated {dropped} older messages to keep workspace history fast (~half of context limit)._"
            });
        }

        return kept;
    }

    /// <summary>
    /// Builds a small, conservative context snippet (max ~1200 chars) from recent archived sessions
    /// in the same workspace &amp; provider bucket so fresh chats retain lightweight continuity.
    /// </summary>
    public string BuildConservativeHistoryContext(
        string? workspaceRoot,
        AiSettings settings,
        string? excludeSessionId = null,
        int maxTotalChars = 1200)
    {
        var sessions = ListSessions(workspaceRoot, settings)
            .Where(s => string.IsNullOrEmpty(excludeSessionId) || !string.Equals(s.SessionId, excludeSessionId, StringComparison.OrdinalIgnoreCase))
            .Take(2)
            .ToList();

        if (sessions.Count == 0)
            return string.Empty;

        var sb = new StringBuilder();
        sb.AppendLine("Recent workspace chat memory (for continuity if relevant):");
        foreach (var s in sessions)
        {
            var loaded = LoadSessionByPath(s.FilePath);
            if (loaded == null) continue;

            var lastUser = loaded.Value.Messages.LastOrDefault(m => m.IsUser)?.Content ?? s.Title;
            var lastAssistant = loaded.Value.Messages.LastOrDefault(m => m.IsAssistant && !string.IsNullOrWhiteSpace(m.Content))?.Content ?? string.Empty;

            string userShort = CollapseSnippet(lastUser, 180);
            string assistantShort = CollapseSnippet(lastAssistant, 240);

            sb.AppendLine($"- [{s.DisplayTime}] Topic: {CollapseSnippet(s.Title, 80)} | Asked: \"{userShort}\" | Outcome: \"{assistantShort}\"");
            if (!string.IsNullOrWhiteSpace(s.LastActionSummary))
            {
                sb.AppendLine($"  Actions: {CollapseSnippet(s.LastActionSummary, 160)}");
            }

            if (sb.Length >= maxTotalChars)
                break;
        }

        string text = sb.ToString().Trim();
        return text.Length > maxTotalChars ? text[..maxTotalChars] + "..." : text;
    }

    private static string CollapseSnippet(string input, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(input)) return string.Empty;
        string singleLine = input.Replace("\r", " ").Replace("\n", " ").Trim();
        while (singleLine.Contains("  ", StringComparison.Ordinal))
            singleLine = singleLine.Replace("  ", " ", StringComparison.Ordinal);

        return singleLine.Length > maxLen ? singleLine[..maxLen] + "..." : singleLine;
    }

    private static string DeriveTitle(IReadOnlyList<AiChatMessage> messages)
    {
        var firstUser = messages.FirstOrDefault(m => m.IsUser && !string.IsNullOrWhiteSpace(m.Content));
        if (firstUser == null) return "AI Chat Session";
        return CollapseSnippet(firstUser.Content, 60);
    }

    private static void PruneOldArchives(string dir)
    {
        try
        {
            var files = new DirectoryInfo(dir)
                .GetFiles("*.json")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Skip(MaxArchivedFilesPerBucket)
                .ToList();

            foreach (var f in files)
            {
                f.Delete();
            }
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[AiChatHistoryService] Prune failed: {ex.Message}");
        }
    }

    private static string SanitizeSegment(string raw, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return fallback;

        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw.Trim())
        {
            if (invalid.Contains(c) || c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|' or ' ')
                sb.Append('_');
            else
                sb.Append(c);
        }

        string cleaned = sb.ToString().Trim('.', '_');
        if (string.IsNullOrWhiteSpace(cleaned) || cleaned == "." || cleaned == "..")
            return fallback;

        return cleaned.Length > 64 ? cleaned[..64] : cleaned;
    }

    private sealed class PersistedChatSession
    {
        public string SessionId { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string WorkspaceName { get; set; } = string.Empty;
        public string ProviderBucket { get; set; } = string.Empty;
        public string ModelName { get; set; } = string.Empty;
        public bool IsArchived { get; set; }
        public DateTime CreatedAtUtc { get; set; }
        public DateTime UpdatedAtUtc { get; set; }
        public List<PersistedChatMessage> Messages { get; set; } = new();
    }

    private sealed class PersistedChatMessage
    {
        public string Role { get; set; } = "user";
        public string Content { get; set; } = string.Empty;
        public string Thoughts { get; set; } = string.Empty;
        public string ActionSummaryText { get; set; } = string.Empty;
        public string ModelBadge { get; set; } = string.Empty;
        public DateTime TimestampUtc { get; set; }
    }
}
