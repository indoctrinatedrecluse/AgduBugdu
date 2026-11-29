using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AgduBugdu.Core.Ai;
using AgduBugdu.Core.Text;
using AgduBugdu.Infrastructure.Ai;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dock.Model.Mvvm.Controls;

namespace AgduBugdu.App.ViewModels.Tools;

public partial class AiChatToolViewModel : Tool
{
    private readonly IAiService _aiService;
    private CancellationTokenSource? _activeCts;

    public ObservableCollection<AiChatMessage> Messages { get; } = new();

    [ObservableProperty] private string _promptInput = string.Empty;
    [ObservableProperty] private bool _isSending;
    [ObservableProperty] private bool _includeActiveFile = true;
    [ObservableProperty] private bool _includeWorkspaceContext = false;
    [ObservableProperty] private string _providerSummary = "Ollama (localhost:11434)";

    public Func<AiSettings>? GetSettingsFunc { get; set; }
    public Func<(string FilePath, string FullText, string SelectedText)?>? GetActiveDocumentContextFunc { get; set; }
    public Func<string?>? GetWorkspaceRootFunc { get; set; }
    public event EventHandler<string>? InsertCodeRequested;
    public event EventHandler? OpenAiSettingsRequested;

    public AiChatToolViewModel(IAiService? aiService = null)
    {
        Id = "AiChat";
        Title = "AI Assistant";
        _aiService = aiService ?? new AiService();
    }

    public void RefreshProviderBadge()
    {
        var s = GetSettingsFunc?.Invoke();
        if (s != null)
        {
            ProviderSummary = $"{s.Provider}: {s.ModelName}";
        }
    }

    [RelayCommand]
    public async Task SendMessageAsync()
    {
        if (IsSending || string.IsNullOrWhiteSpace(PromptInput)) return;

        string userPrompt = PromptInput.Trim();
        PromptInput = string.Empty;

        var settings = GetSettingsFunc?.Invoke() ?? new AiSettings();
        RefreshProviderBadge();

        Messages.Add(new AiChatMessage { Role = "user", Content = userPrompt });
        IsSending = true;

        _activeCts?.Cancel();
        _activeCts = new CancellationTokenSource();

        try
        {
            var payloadMessages = new List<AiChatMessage>
            {
                new()
                {
                    Role = "system",
                    Content = "You are AgduBugdu's embedded coding assistant. Give concise, accurate, idiomatic software engineering answers."
                }
            };

            var contextSb = new StringBuilder();
            if (IncludeActiveFile)
            {
                var docCtx = GetActiveDocumentContextFunc?.Invoke();
                if (docCtx.HasValue)
                {
                    var (path, fullText, sel) = docCtx.Value;
                    string name = string.IsNullOrEmpty(path) ? "Untitled" : Path.GetFileName(path);
                    if (!string.IsNullOrEmpty(sel))
                    {
                        contextSb.AppendLine($"Active Selection in {name}:");
                        contextSb.AppendLine("```");
                        contextSb.AppendLine(sel.Length > 4000 ? sel.Substring(0, 4000) : sel);
                        contextSb.AppendLine("```");
                    }
                    else if (!string.IsNullOrEmpty(fullText))
                    {
                        contextSb.AppendLine($"Active File ({name}):");
                        contextSb.AppendLine("```");
                        contextSb.AppendLine(fullText.Length > 6000 ? fullText.Substring(0, 6000) : fullText);
                        contextSb.AppendLine("```");
                    }
                }
            }

            if (IncludeWorkspaceContext)
            {
                string? wsRoot = GetWorkspaceRootFunc?.Invoke();
                if (!string.IsNullOrEmpty(wsRoot) && Directory.Exists(wsRoot))
                {
                    // Extract longest keyword (> 3 chars) for workspace retrieval
                    var keyword = userPrompt
                        .Split(new[] { ' ', '\t', ',', '.', '?', '!', '(', ')' }, StringSplitOptions.RemoveEmptyEntries)
                        .OrderByDescending(w => w.Length)
                        .FirstOrDefault(w => w.Length >= 4);

                    if (!string.IsNullOrEmpty(keyword))
                    {
                        var summary = await WorkspaceSearchEngine.SearchWorkspaceAsync(
                            wsRoot,
                            new WorkspaceSearchOptions(keyword, MatchCase: false, WholeWord: false, UseRegex: false, MaxResults: 6),
                            progress: null,
                            cancellationToken: _activeCts.Token).ConfigureAwait(false);

                        var matches = summary.FileResults.SelectMany(f => f.Matches).Take(6).ToList();
                        if (matches.Count > 0)
                        {
                            contextSb.AppendLine($"Workspace Matches for '{keyword}':");
                            foreach (var m in matches)
                            {
                                contextSb.AppendLine($"- {m.RelativePath}:{m.LineNumber}: {m.LineText}");
                            }
                        }
                    }
                }
            }

            // Add recent conversation turns
            foreach (var msg in Messages.Skip(Math.Max(0, Messages.Count - 8)).Take(Messages.Count - 1))
            {
                payloadMessages.Add(msg);
            }

            string finalUserMessage = contextSb.Length > 0
                ? $"{contextSb}\nQuestion:\n{userPrompt}"
                : userPrompt;

            payloadMessages.Add(new AiChatMessage { Role = "user", Content = finalUserMessage });

            var resp = await _aiService.ChatAsync(settings, payloadMessages, _activeCts.Token).ConfigureAwait(false);

            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (resp.Success)
                {
                    Messages.Add(new AiChatMessage { Role = "assistant", Content = resp.Content });
                }
                else
                {
                    Messages.Add(new AiChatMessage
                    {
                        Role = "assistant",
                        Content = $"⚠ Error: {resp.ErrorMessage ?? "Unknown AI request failure"}"
                    });
                }
                IsSending = false;
            });
        }
        catch (OperationCanceledException)
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() => IsSending = false);
        }
        catch (Exception ex)
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                Messages.Add(new AiChatMessage { Role = "assistant", Content = $"⚠ {ex.Message}" });
                IsSending = false;
            });
        }
    }

    [RelayCommand]
    public void StopGeneration()
    {
        _activeCts?.Cancel();
        IsSending = false;
    }

    [RelayCommand]
    public void ClearHistory()
    {
        Messages.Clear();
    }

    [RelayCommand]
    public void InsertCodeReply(AiChatMessage? message)
    {
        if (message == null || string.IsNullOrWhiteSpace(message.Content)) return;
        string code = AiService.StripMarkdownCodeFences(message.Content);
        // If there's an embedded fenced block inside prose, extract the first fenced block
        int fenceStart = message.Content.IndexOf("```", StringComparison.Ordinal);
        if (fenceStart >= 0)
        {
            int nl = message.Content.IndexOf('\n', fenceStart);
            int fenceEnd = nl >= 0 ? message.Content.IndexOf("```", nl + 1, StringComparison.Ordinal) : -1;
            if (nl >= 0 && fenceEnd > nl)
            {
                code = message.Content.Substring(nl + 1, fenceEnd - nl - 1).Trim('\r', '\n');
            }
        }
        InsertCodeRequested?.Invoke(this, code);
    }

    [RelayCommand]
    public void OpenSettings()
    {
        OpenAiSettingsRequested?.Invoke(this, EventArgs.Empty);
    }
}
