using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using AgduBugdu.Core.Ai;
using Microsoft.ML.Tokenizers;

namespace AgduBugdu.Infrastructure.Ai;

/// <summary>
/// Manages accurate BPE token counting using Microsoft.ML.Tokenizers (Tiktoken o200k_base / cl100k_base)
/// so conversation budgeting and compaction trigger accurately before hitting model limits.
/// </summary>
public static class TokenBudgetManager
{
    private static readonly ConcurrentDictionary<string, Tokenizer> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static Tokenizer ResolveTokenizer(string? modelId = null)
    {
        string key = string.IsNullOrWhiteSpace(modelId) ? "gpt-4o" : modelId.Trim();
        return Cache.GetOrAdd(key, static m =>
        {
            try
            {
                // o200k_base covers GPT-4o/4.1/o1/o3 and closely approximates modern dense BPE models
                if (m.Contains("gpt-4o", StringComparison.OrdinalIgnoreCase) ||
                    m.Contains("o1", StringComparison.OrdinalIgnoreCase) ||
                    m.Contains("o3", StringComparison.OrdinalIgnoreCase) ||
                    m.Contains("gemini", StringComparison.OrdinalIgnoreCase) ||
                    m.Contains("claude", StringComparison.OrdinalIgnoreCase) ||
                    m.Contains("deepseek", StringComparison.OrdinalIgnoreCase))
                {
                    return TiktokenTokenizer.CreateForModel("gpt-4o");
                }

                return TiktokenTokenizer.CreateForModel("gpt-4");
            }
            catch
            {
                return TiktokenTokenizer.CreateForEncoding("cl100k_base");
            }
        });
    }

    public static int CountTokens(string? text, string? modelId = null)
    {
        if (string.IsNullOrEmpty(text))
            return 0;

        try
        {
            return ResolveTokenizer(modelId).CountTokens(text);
        }
        catch
        {
            return Math.Max(1, text.Length / 4);
        }
    }

    public static int CountConversationTokens(IEnumerable<AiChatMessage> messages, string? modelId = null)
    {
        int total = 0;
        var tokenizer = ResolveTokenizer(modelId);
        foreach (var msg in messages)
        {
            // ~4 overhead tokens per chat message envelope
            total += 4;
            if (!string.IsNullOrEmpty(msg.Role)) total += tokenizer.CountTokens(msg.Role);
            if (!string.IsNullOrEmpty(msg.Content)) total += tokenizer.CountTokens(msg.Content);
        }
        return total;
    }

    public static bool ShouldCompact(IEnumerable<AiChatMessage> messages, AiSettings settings)
    {
        if (!settings.EnableAutoCompaction)
            return false;

        int budget = Math.Max(2048, settings.MaxContextTokens);
        int thresholdTokens = (int)(budget * 0.78);
        return CountConversationTokens(messages, settings.ModelName) > thresholdTokens;
    }
}
