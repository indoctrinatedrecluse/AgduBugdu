using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace AgduBugdu.Core.Ai;

/// <summary>
/// Thread-safe per-query tracker for Read, Write, and Command tool executions
/// across both MEAI WorkspaceAiTools and Antigravity ACP sessions.
/// Produces a concise post-run summary of writes and commands.
/// </summary>
public sealed class AiActionTracker
{
    private readonly object _lock = new();
    private readonly List<AiRunActionItem> _items = new();

    public void RecordRead(string target, string detail = "")
        => Record(AiToolKind.Read, target, detail, approved: true, succeeded: true);

    public void RecordWrite(string target, string detail = "", bool approved = true, bool succeeded = true)
        => Record(AiToolKind.Write, target, detail, approved, succeeded);

    public void RecordCommand(string commandLine, string detail = "", bool approved = true, bool succeeded = true)
        => Record(AiToolKind.Command, commandLine, detail, approved, succeeded);

    public void Record(AiToolKind kind, string target, string detail, bool approved, bool succeeded)
    {
        if (string.IsNullOrWhiteSpace(target)) return;
        lock (_lock)
        {
            _items.Add(new AiRunActionItem
            {
                Kind = kind,
                Target = target.Trim(),
                Detail = detail ?? string.Empty,
                Approved = approved,
                Succeeded = succeeded,
                Timestamp = DateTime.UtcNow
            });
        }
    }

    public IReadOnlyList<AiRunActionItem> GetItemsSnapshot()
    {
        lock (_lock)
        {
            return _items.ToList();
        }
    }

    /// <summary>
    /// Formats a clean, compact post-run summary focusing on writes and commands (plus reads count if present).
    /// Returns empty string when no writes or commands occurred.
    /// </summary>
    public string BuildWriteAndCommandSummary()
    {
        List<AiRunActionItem> snapshot;
        lock (_lock)
        {
            if (_items.Count == 0) return string.Empty;
            snapshot = _items.ToList();
        }

        var writes = snapshot.Where(i => i.Kind == AiToolKind.Write).ToList();
        var commands = snapshot.Where(i => i.Kind == AiToolKind.Command).ToList();
        int reads = snapshot.Count(i => i.Kind == AiToolKind.Read);

        if (writes.Count == 0 && commands.Count == 0)
            return string.Empty;

        var sb = new StringBuilder();
        sb.Append($"Run Actions Summary");
        if (reads > 0) sb.Append($" ({reads} read{(reads == 1 ? "" : "s")})");
        sb.AppendLine(":");

        if (writes.Count > 0)
        {
            var distinctPaths = writes.Select(w => w.Target).Distinct(StringComparer.OrdinalIgnoreCase).Take(8).ToList();
            sb.Append($"• Writes ({writes.Count}): {string.Join(", ", distinctPaths)}");
            if (writes.Any(w => !w.Approved)) sb.Append(" [some denied]");
            else if (writes.Any(w => !w.Succeeded)) sb.Append(" [some failed]");
            sb.AppendLine();
        }

        if (commands.Count > 0)
        {
            sb.AppendLine($"• Commands ({commands.Count}):");
            foreach (var cmd in commands.Take(6))
            {
                string statusTag = !cmd.Approved ? "DENIED" : cmd.Succeeded ? "OK" : "FAILED";
                string detailPart = string.IsNullOrWhiteSpace(cmd.Detail) ? string.Empty : $" — {cmd.Detail}";
                sb.AppendLine($"   - [{statusTag}] `{cmd.Target}`{detailPart}");
            }
        }

        return sb.ToString().TrimEnd();
    }
}
