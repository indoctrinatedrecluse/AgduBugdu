using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using AgduBugdu.Core.Lsp;
using AgduBugdu.Core.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dock.Model.Mvvm.Controls;

namespace AgduBugdu.App.ViewModels.Tools;

public partial class ProblemsToolViewModel : Tool
{
    public ObservableCollection<LspDiagnostic> Diagnostics { get; } = new();
    public ObservableCollection<WorkspaceTaskDefinition> DiscoveredTasks { get; } = new();

    [ObservableProperty] private WorkspaceTaskDefinition? _selectedTask;
    [ObservableProperty] private string _summaryText = "0 Errors, 0 Warnings";
    [ObservableProperty] private string _taskOutputLog = string.Empty;
    [ObservableProperty] private bool _isTaskRunning;
    [ObservableProperty] private string _lspStatusText = "LSP Idle";

    private string? _workspaceRoot;

    public event EventHandler<LspDiagnostic>? DiagnosticSelected;
    public event EventHandler<List<LspDiagnostic>>? BuildDiagnosticsUpdated;

    public ProblemsToolViewModel()
    {
        Id = "Problems";
        Title = "Problems & Tasks";
    }

    public void SetWorkspace(string? workspacePath)
    {
        _workspaceRoot = workspacePath;
        DiscoveredTasks.Clear();
        foreach (var task in WorkspaceTaskEngine.DiscoverTasks(workspacePath))
        {
            DiscoveredTasks.Add(task);
        }
        SelectedTask = DiscoveredTasks.FirstOrDefault();
    }

    public void UpdateDiagnostics(IEnumerable<LspDiagnostic> diagnostics)
    {
        Diagnostics.Clear();
        int errors = 0;
        int warnings = 0;

        foreach (var d in diagnostics)
        {
            Diagnostics.Add(d);
            if (d.Severity == LspDiagnosticSeverity.Error) errors++;
            else if (d.Severity == LspDiagnosticSeverity.Warning) warnings++;
        }

        SummaryText = $"{errors} Error(s), {warnings} Warning(s)";
        Title = errors + warnings > 0 ? $"Problems ({errors + warnings})" : "Problems & Tasks";
    }

    [RelayCommand]
    public void NavigateToDiagnostic(LspDiagnostic? diagnostic)
    {
        if (diagnostic != null)
        {
            DiagnosticSelected?.Invoke(this, diagnostic);
        }
    }

    [RelayCommand]
    public void ClearDiagnostics()
    {
        Diagnostics.Clear();
        SummaryText = "0 Errors, 0 Warnings";
        Title = "Problems & Tasks";
        TaskOutputLog = string.Empty;
    }

    [RelayCommand]
    public async Task RunSelectedTaskAsync()
    {
        if (SelectedTask == null || IsTaskRunning) return;

        IsTaskRunning = true;
        TaskOutputLog = $"> {SelectedTask.DisplayCommand} (in {SelectedTask.WorkingDirectory})\n";

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = SelectedTask.Command,
                WorkingDirectory = SelectedTask.WorkingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            if (!string.IsNullOrWhiteSpace(SelectedTask.Arguments))
            {
                foreach (var arg in SelectedTask.Arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    psi.ArgumentList.Add(arg);
                }
            }

            var sb = new StringBuilder();
            using var proc = new Process { StartInfo = psi };
            proc.OutputDataReceived += (s, e) => { if (e.Data != null) sb.AppendLine(e.Data); };
            proc.ErrorDataReceived += (s, e) => { if (e.Data != null) sb.AppendLine(e.Data); };

            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            await proc.WaitForExitAsync().ConfigureAwait(false);

            string output = sb.ToString();
            var parsed = WorkspaceTaskEngine.ParseCompilerDiagnostics(output, _workspaceRoot);

            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                TaskOutputLog += output + $"\n[Task exited with code {proc.ExitCode}]";
                UpdateDiagnostics(parsed);
                BuildDiagnosticsUpdated?.Invoke(this, parsed);
                IsTaskRunning = false;
            });
        }
        catch (Exception ex)
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                TaskOutputLog += $"\n[Failed to launch task: {ex.Message}]";
                IsTaskRunning = false;
            });
        }
    }
}
