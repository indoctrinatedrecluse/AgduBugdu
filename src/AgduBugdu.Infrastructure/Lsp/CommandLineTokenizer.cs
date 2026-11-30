using System;
using System.Collections.Generic;
using System.Text;

namespace AgduBugdu.Infrastructure.Lsp;

/// <summary>
/// Quote-aware command-line argument tokenizer for spawning language servers cleanly via ArgumentList.
/// Supports double quotes, single quotes, and backslash escapes without invoking a shell.
/// </summary>
public static class CommandLineTokenizer
{
    public static List<string> Tokenize(string? arguments)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(arguments))
            return result;

        var current = new StringBuilder();
        bool inDoubleQuotes = false;
        bool inSingleQuotes = false;
        bool hasToken = false;

        for (int i = 0; i < arguments.Length; i++)
        {
            char c = arguments[i];

            if (c == '\\' && i + 1 < arguments.Length && !inSingleQuotes)
            {
                char next = arguments[i + 1];
                if (next == '"' || next == '\\' || (next == '\'' && !inDoubleQuotes))
                {
                    current.Append(next);
                    hasToken = true;
                    i++;
                    continue;
                }
            }

            if (c == '"' && !inSingleQuotes)
            {
                inDoubleQuotes = !inDoubleQuotes;
                hasToken = true;
                continue;
            }

            if (c == '\'' && !inDoubleQuotes)
            {
                inSingleQuotes = !inSingleQuotes;
                hasToken = true;
                continue;
            }

            if (char.IsWhiteSpace(c) && !inDoubleQuotes && !inSingleQuotes)
            {
                if (hasToken || current.Length > 0)
                {
                    result.Add(current.ToString());
                    current.Clear();
                    hasToken = false;
                }
                continue;
            }

            current.Append(c);
            hasToken = true;
        }

        if (hasToken || current.Length > 0)
        {
            result.Add(current.ToString());
        }

        return result;
    }
}
