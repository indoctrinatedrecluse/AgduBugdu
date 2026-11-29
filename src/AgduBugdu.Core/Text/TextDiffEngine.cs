using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace AgduBugdu.Core.Text;

public enum DiffRowKind
{
    Unchanged,
    Added,
    Removed,
    Modified
}

public sealed class SideBySideDiffRow
{
    public int? LeftLineNumber { get; init; }
    public int? RightLineNumber { get; init; }
    public string LeftText { get; init; } = string.Empty;
    public string RightText { get; init; } = string.Empty;
    public DiffRowKind Kind { get; init; }

    public string LeftBackground => Kind switch
    {
        DiffRowKind.Removed => "#3B181E",
        DiffRowKind.Modified => "#3A2E14",
        _ => "Transparent"
    };

    public string RightBackground => Kind switch
    {
        DiffRowKind.Added => "#163322",
        DiffRowKind.Modified => "#1A332D",
        _ => "Transparent"
    };

    public string LeftMarker => Kind switch
    {
        DiffRowKind.Removed => "-",
        DiffRowKind.Modified => "~",
        _ => " "
    };

    public string RightMarker => Kind switch
    {
        DiffRowKind.Added => "+",
        DiffRowKind.Modified => "~",
        _ => " "
    };
}

public sealed class TextDiffResult
{
    public List<SideBySideDiffRow> Rows { get; init; } = new();
    public int AdditionsCount { get; init; }
    public int DeletionsCount { get; init; }
    public int ModificationsCount { get; init; }
    public string UnifiedDiffText { get; init; } = string.Empty;
    public bool AreIdentical => AdditionsCount == 0 && DeletionsCount == 0 && ModificationsCount == 0;
}

public enum ConflictResolutionChoice
{
    CurrentOurs,
    IncomingTheirs,
    BothOursThenTheirs
}

public sealed class MergeConflictBlock
{
    public int Index { get; init; }
    public int StartLine { get; init; } // 1-based line of <<<<<<<
    public int EndLine { get; init; }   // 1-based line of >>>>>>>
    public string CurrentLabel { get; init; } = "Current (Ours)";
    public string IncomingLabel { get; init; } = "Incoming (Theirs)";
    public string CurrentContent { get; init; } = string.Empty;
    public string? BaseContent { get; init; }
    public string IncomingContent { get; init; } = string.Empty;
    public bool HasBase => BaseContent != null;
}

public static class TextDiffEngine
{
    private static string[] SplitLines(string text)
    {
        if (string.IsNullOrEmpty(text))
            return Array.Empty<string>();
        return text.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n');
    }

    public static TextDiffResult ComputeDiff(string leftTitle, string rightTitle, string leftText, string rightText)
    {
        var leftLines = SplitLines(leftText);
        var rightLines = SplitLines(rightText);

        // Trim identical prefix & suffix for O(1) fast path on typical edits
        int prefix = 0;
        int minLen = Math.Min(leftLines.Length, rightLines.Length);
        while (prefix < minLen && leftLines[prefix] == rightLines[prefix])
        {
            prefix++;
        }

        int suffix = 0;
        while (suffix < (minLen - prefix) &&
               leftLines[leftLines.Length - 1 - suffix] == rightLines[rightLines.Length - 1 - suffix])
        {
            suffix++;
        }

        var rows = new List<SideBySideDiffRow>(Math.Max(leftLines.Length, rightLines.Length));

        // 1. Unchanged prefix
        for (int i = 0; i < prefix; i++)
        {
            rows.Add(new SideBySideDiffRow
            {
                LeftLineNumber = i + 1,
                RightLineNumber = i + 1,
                LeftText = leftLines[i],
                RightText = rightLines[i],
                Kind = DiffRowKind.Unchanged
            });
        }

        // 2. Changed middle slice via LCS
        int leftMidLen = leftLines.Length - prefix - suffix;
        int rightMidLen = rightLines.Length - prefix - suffix;

        var rawOps = ComputeMiddleOps(leftLines, prefix, leftMidLen, rightLines, prefix, rightMidLen);

        int addCount = 0;
        int delCount = 0;
        int modCount = 0;

        // Coalesce consecutive Removed + Added runs into Modified pairs for clean Side-by-Side display
        int idx = 0;
        while (idx < rawOps.Count)
        {
            if (rawOps[idx].Kind == DiffRowKind.Unchanged)
            {
                rows.Add(rawOps[idx]);
                idx++;
                continue;
            }

            var removedBatch = new List<SideBySideDiffRow>();
            var addedBatch = new List<SideBySideDiffRow>();

            while (idx < rawOps.Count && rawOps[idx].Kind == DiffRowKind.Removed)
            {
                removedBatch.Add(rawOps[idx]);
                idx++;
            }
            while (idx < rawOps.Count && rawOps[idx].Kind == DiffRowKind.Added)
            {
                addedBatch.Add(rawOps[idx]);
                idx++;
            }

            // If removed/added appear interleaved, just emit cleanly
            int paired = Math.Min(removedBatch.Count, addedBatch.Count);
            for (int p = 0; p < paired; p++)
            {
                rows.Add(new SideBySideDiffRow
                {
                    LeftLineNumber = removedBatch[p].LeftLineNumber,
                    RightLineNumber = addedBatch[p].RightLineNumber,
                    LeftText = removedBatch[p].LeftText,
                    RightText = addedBatch[p].RightText,
                    Kind = DiffRowKind.Modified
                });
                modCount++;
            }

            for (int r = paired; r < removedBatch.Count; r++)
            {
                rows.Add(removedBatch[r]);
                delCount++;
            }

            for (int a = paired; a < addedBatch.Count; a++)
            {
                rows.Add(addedBatch[a]);
                addCount++;
            }
        }

        // 3. Unchanged suffix
        for (int s = 0; s < suffix; s++)
        {
            int lIdx = leftLines.Length - suffix + s;
            int rIdx = rightLines.Length - suffix + s;
            rows.Add(new SideBySideDiffRow
            {
                LeftLineNumber = lIdx + 1,
                RightLineNumber = rIdx + 1,
                LeftText = leftLines[lIdx],
                RightText = rightLines[rIdx],
                Kind = DiffRowKind.Unchanged
            });
        }

        string unified = BuildUnifiedDiff(leftTitle, rightTitle, rows);

        return new TextDiffResult
        {
            Rows = rows,
            AdditionsCount = addCount,
            DeletionsCount = delCount,
            ModificationsCount = modCount,
            UnifiedDiffText = unified
        };
    }

    private static List<SideBySideDiffRow> ComputeMiddleOps(
        string[] left, int leftStart, int m,
        string[] right, int rightStart, int n)
    {
        var ops = new List<SideBySideDiffRow>();

        if (m == 0 && n == 0)
            return ops;

        if (m == 0)
        {
            for (int j = 0; j < n; j++)
            {
                ops.Add(new SideBySideDiffRow
                {
                    RightLineNumber = rightStart + j + 1,
                    RightText = right[rightStart + j],
                    Kind = DiffRowKind.Added
                });
            }
            return ops;
        }

        if (n == 0)
        {
            for (int i = 0; i < m; i++)
            {
                ops.Add(new SideBySideDiffRow
                {
                    LeftLineNumber = leftStart + i + 1,
                    LeftText = left[leftStart + i],
                    Kind = DiffRowKind.Removed
                });
            }
            return ops;
        }

        // Guard memory if huge diff slice (> 2500 x 2500 cells) by emitting line-by-line block comparison
        if ((long)m * n > 6_250_000)
        {
            for (int i = 0; i < m; i++)
            {
                ops.Add(new SideBySideDiffRow
                {
                    LeftLineNumber = leftStart + i + 1,
                    LeftText = left[leftStart + i],
                    Kind = DiffRowKind.Removed
                });
            }
            for (int j = 0; j < n; j++)
            {
                ops.Add(new SideBySideDiffRow
                {
                    RightLineNumber = rightStart + j + 1,
                    RightText = right[rightStart + j],
                    Kind = DiffRowKind.Added
                });
            }
            return ops;
        }

        var dp = new int[m + 1, n + 1];
        for (int i = m - 1; i >= 0; i--)
        {
            for (int j = n - 1; j >= 0; j--)
            {
                if (left[leftStart + i] == right[rightStart + j])
                {
                    dp[i, j] = 1 + dp[i + 1, j + 1];
                }
                else
                {
                    dp[i, j] = Math.Max(dp[i + 1, j], dp[i, j + 1]);
                }
            }
        }

        int li = 0;
        int ri = 0;
        while (li < m && ri < n)
        {
            if (left[leftStart + li] == right[rightStart + ri])
            {
                ops.Add(new SideBySideDiffRow
                {
                    LeftLineNumber = leftStart + li + 1,
                    RightLineNumber = rightStart + ri + 1,
                    LeftText = left[leftStart + li],
                    RightText = right[rightStart + ri],
                    Kind = DiffRowKind.Unchanged
                });
                li++;
                ri++;
            }
            else if (dp[li + 1, ri] >= dp[li, ri + 1])
            {
                ops.Add(new SideBySideDiffRow
                {
                    LeftLineNumber = leftStart + li + 1,
                    LeftText = left[leftStart + li],
                    Kind = DiffRowKind.Removed
                });
                li++;
            }
            else
            {
                ops.Add(new SideBySideDiffRow
                {
                    RightLineNumber = rightStart + ri + 1,
                    RightText = right[rightStart + ri],
                    Kind = DiffRowKind.Added
                });
                ri++;
            }
        }

        while (li < m)
        {
            ops.Add(new SideBySideDiffRow
            {
                LeftLineNumber = leftStart + li + 1,
                LeftText = left[leftStart + li],
                Kind = DiffRowKind.Removed
            });
            li++;
        }

        while (ri < n)
        {
            ops.Add(new SideBySideDiffRow
            {
                RightLineNumber = rightStart + ri + 1,
                RightText = right[rightStart + ri],
                Kind = DiffRowKind.Added
            });
            ri++;
        }

        return ops;
    }

    private static string BuildUnifiedDiff(string leftTitle, string rightTitle, List<SideBySideDiffRow> rows)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"--- {leftTitle}");
        sb.AppendLine($"+++ {rightTitle}");

        foreach (var row in rows)
        {
            switch (row.Kind)
            {
                case DiffRowKind.Unchanged:
                    sb.AppendLine($"  {row.LeftText}");
                    break;
                case DiffRowKind.Removed:
                    sb.AppendLine($"- {row.LeftText}");
                    break;
                case DiffRowKind.Added:
                    sb.AppendLine($"+ {row.RightText}");
                    break;
                case DiffRowKind.Modified:
                    sb.AppendLine($"- {row.LeftText}");
                    sb.AppendLine($"+ {row.RightText}");
                    break;
            }
        }
        return sb.ToString();
    }

    public static bool HasMergeConflicts(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        return text.Contains("<<<<<<<", StringComparison.Ordinal) &&
               text.Contains("=======", StringComparison.Ordinal) &&
               text.Contains(">>>>>>>", StringComparison.Ordinal);
    }

    public static List<MergeConflictBlock> ParseConflicts(string text)
    {
        var blocks = new List<MergeConflictBlock>();
        if (string.IsNullOrEmpty(text)) return blocks;

        var lines = SplitLines(text);
        int i = 0;
        int conflictIdx = 0;

        while (i < lines.Length)
        {
            if (lines[i].StartsWith("<<<<<<<", StringComparison.Ordinal))
            {
                int startLine = i + 1;
                string currentLabel = lines[i].Length > 7 ? lines[i].Substring(7).Trim() : "Current (Ours)";
                if (string.IsNullOrEmpty(currentLabel)) currentLabel = "Current (Ours)";

                var ours = new List<string>();
                List<string>? baseLines = null;
                var theirs = new List<string>();

                int state = 0; // 0=ours, 1=base, 2=theirs
                int j = i + 1;
                bool closed = false;
                string incomingLabel = "Incoming (Theirs)";

                while (j < lines.Length)
                {
                    if (state == 0 && lines[j].StartsWith("|||||||", StringComparison.Ordinal))
                    {
                        state = 1;
                        baseLines = new List<string>();
                    }
                    else if ((state == 0 || state == 1) && lines[j].StartsWith("=======", StringComparison.Ordinal))
                    {
                        state = 2;
                    }
                    else if (state == 2 && lines[j].StartsWith(">>>>>>>", StringComparison.Ordinal))
                    {
                        incomingLabel = lines[j].Length > 7 ? lines[j].Substring(7).Trim() : "Incoming (Theirs)";
                        if (string.IsNullOrEmpty(incomingLabel)) incomingLabel = "Incoming (Theirs)";
                        closed = true;
                        break;
                    }
                    else
                    {
                        if (state == 0) ours.Add(lines[j]);
                        else if (state == 1) baseLines?.Add(lines[j]);
                        else theirs.Add(lines[j]);
                    }
                    j++;
                }

                if (closed)
                {
                    blocks.Add(new MergeConflictBlock
                    {
                        Index = conflictIdx++,
                        StartLine = startLine,
                        EndLine = j + 1,
                        CurrentLabel = currentLabel,
                        IncomingLabel = incomingLabel,
                        CurrentContent = string.Join("\n", ours),
                        BaseContent = baseLines != null ? string.Join("\n", baseLines) : null,
                        IncomingContent = string.Join("\n", theirs)
                    });
                    i = j + 1;
                    continue;
                }
            }
            i++;
        }

        return blocks;
    }

    public static string ResolveConflict(string sourceText, int conflictIndex, ConflictResolutionChoice choice)
    {
        if (string.IsNullOrEmpty(sourceText)) return sourceText;
        bool usesCrlf = sourceText.Contains("\r\n", StringComparison.Ordinal);
        string newline = usesCrlf ? "\r\n" : "\n";

        var conflicts = ParseConflicts(sourceText);
        if (conflictIndex < 0 || conflictIndex >= conflicts.Count)
            return sourceText;

        var target = conflicts[conflictIndex];
        var lines = SplitLines(sourceText).ToList();

        int zeroStart = target.StartLine - 1;
        int count = target.EndLine - target.StartLine + 1;

        var replacementLines = new List<string>();
        switch (choice)
        {
            case ConflictResolutionChoice.CurrentOurs:
                if (!string.IsNullOrEmpty(target.CurrentContent))
                    replacementLines.AddRange(target.CurrentContent.Split('\n'));
                else if (lines.Count > zeroStart + 1 && !lines[zeroStart + 1].StartsWith("=======") && !lines[zeroStart + 1].StartsWith("|||||||"))
                    replacementLines.Add(string.Empty);
                break;

            case ConflictResolutionChoice.IncomingTheirs:
                if (!string.IsNullOrEmpty(target.IncomingContent))
                    replacementLines.AddRange(target.IncomingContent.Split('\n'));
                break;

            case ConflictResolutionChoice.BothOursThenTheirs:
                if (!string.IsNullOrEmpty(target.CurrentContent))
                    replacementLines.AddRange(target.CurrentContent.Split('\n'));
                if (!string.IsNullOrEmpty(target.IncomingContent))
                    replacementLines.AddRange(target.IncomingContent.Split('\n'));
                break;
        }

        lines.RemoveRange(zeroStart, count);
        lines.InsertRange(zeroStart, replacementLines);

        return string.Join(newline, lines);
    }
}
