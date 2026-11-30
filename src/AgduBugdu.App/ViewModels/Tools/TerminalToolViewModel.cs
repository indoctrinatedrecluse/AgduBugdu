using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using AgduBugdu.Infrastructure.Terminal;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dock.Model.Mvvm.Controls;

namespace AgduBugdu.App.ViewModels.Tools;

public partial class TerminalToolViewModel : Tool, IDisposable
{
    public event EventHandler? ResetSizeRequested;
    public event EventHandler? MinimizeRequested;

    public ObservableCollection<TerminalSessionItem> Sessions { get; } = new();

    [ObservableProperty]
    private TerminalSessionItem? _selectedSession;

    [ObservableProperty]
    private TerminalSessionItem? _splitSession;

    [ObservableProperty]
    private bool _isSplitView;

    [ObservableProperty]
    private bool _isSearchVisible;

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private int _searchMatchCount;

    [ObservableProperty]
    private string? _shellProgram;

    [ObservableProperty]
    private string? _shellArguments;

    public string TerminalOutput
    {
        get => SelectedSession?.TerminalOutput ?? string.Empty;
        set
        {
            if (SelectedSession != null)
                SelectedSession.TerminalOutput = value;
            OnPropertyChanged();
        }
    }

    public string CommandInput
    {
        get => SelectedSession?.CommandInput ?? string.Empty;
        set
        {
            if (SelectedSession != null)
                SelectedSession.CommandInput = value;
            OnPropertyChanged();
        }
    }

    public bool IsTuiMode
    {
        get => SelectedSession?.IsTuiMode ?? false;
        set
        {
            if (SelectedSession != null && SelectedSession.IsTuiMode != value)
            {
                SelectedSession.IsTuiMode = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(TuiModeButtonText));
                OnPropertyChanged(nameof(TuiModeButtonBackground));
                OnPropertyChanged(nameof(TuiModeButtonBorder));
            }
        }
    }

    public string TuiModeButtonText => IsTuiMode ? "🎮 TUI: ON" : "🎮 TUI: OFF";
    public string TuiModeButtonBackground => IsTuiMode ? "#065F46" : "#2A2A2D";
    public string TuiModeButtonBorder => IsTuiMode ? "#10B981" : "#444444";

    [RelayCommand]
    public void ToggleTuiMode()
    {
        IsTuiMode = !IsTuiMode;
    }

    [RelayCommand]
    public async Task SendInterruptAsync(string? raw)
    {
        if (SelectedSession == null || string.IsNullOrEmpty(raw)) return;
        string seq = TuiKeyTranslator.ResolveTuiAction(raw);
        await SelectedSession.SendRawInputAsync(seq);
    }

    [RelayCommand]
    public async Task SendSplitInterruptAsync(string? raw)
    {
        if (SplitSession == null || string.IsNullOrEmpty(raw)) return;
        string seq = TuiKeyTranslator.ResolveTuiAction(raw);
        await SplitSession.SendRawInputAsync(seq);
    }

    public TerminalToolViewModel()
    {
        Id = "Terminal";
        Title = "Terminal";

        var defaultSession = new TerminalSessionItem("PowerShell 1", ShellType.PowerShell);
        defaultSession.IsSelected = true;
        defaultSession.PropertyChanged += OnSessionPropertyChanged;
        Sessions.Add(defaultSession);
        SelectedSession = defaultSession;
    }

    partial void OnSelectedSessionChanged(TerminalSessionItem? oldValue, TerminalSessionItem? newValue)
    {
        if (oldValue != null)
        {
            oldValue.IsSelected = false;
            oldValue.PropertyChanged -= OnSessionPropertyChanged;
        }
        if (newValue != null)
        {
            newValue.IsSelected = true;
            newValue.PropertyChanged += OnSessionPropertyChanged;
        }
        OnPropertyChanged(nameof(TerminalOutput));
        OnPropertyChanged(nameof(CommandInput));
        OnPropertyChanged(nameof(IsTuiMode));
        OnPropertyChanged(nameof(TuiModeButtonText));
        OnPropertyChanged(nameof(TuiModeButtonBackground));
        OnPropertyChanged(nameof(TuiModeButtonBorder));
    }

    private void OnSessionPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TerminalSessionItem.IsTuiMode))
        {
            OnPropertyChanged(nameof(IsTuiMode));
            OnPropertyChanged(nameof(TuiModeButtonText));
            OnPropertyChanged(nameof(TuiModeButtonBackground));
            OnPropertyChanged(nameof(TuiModeButtonBorder));
        }
    }

    public void AddSession(ShellType shellType = ShellType.PowerShell, string? customProgram = null, string? workingDir = null)
    {
        int count = Sessions.Count(s => s.ShellType == shellType) + 1;
        string name = shellType switch
        {
            ShellType.PowerShell => "PowerShell",
            ShellType.CommandPrompt => "CMD",
            ShellType.GitBash => "Git Bash",
            ShellType.Wsl => "WSL",
            _ => "Terminal"
        };
        string title = $"{name} {count}";
        var session = new TerminalSessionItem(title, shellType, customProgram, null, workingDir);
        Sessions.Add(session);
        SelectedSession = session;
    }

    [RelayCommand]
    public void AddPowerShell() => AddSession(ShellType.PowerShell);

    [RelayCommand]
    public void AddCommandPrompt() => AddSession(ShellType.CommandPrompt);

    [RelayCommand]
    public void AddGitBash() => AddSession(ShellType.GitBash);

    [RelayCommand]
    public void AddWsl() => AddSession(ShellType.Wsl);

    [RelayCommand]
    public void SelectSession(TerminalSessionItem? session)
    {
        if (session != null)
        {
            SelectedSession = session;
            OnPropertyChanged(nameof(TerminalOutput));
            OnPropertyChanged(nameof(CommandInput));
        }
    }

    [RelayCommand]
    public void CloseSession(TerminalSessionItem? session)
    {
        var target = session ?? SelectedSession;
        if (target == null) return;

        target.Dispose();
        Sessions.Remove(target);

        if (SplitSession == target)
        {
            SplitSession = null;
            IsSplitView = false;
        }

        if (SelectedSession == target)
        {
            SelectedSession = Sessions.LastOrDefault();
        }

        if (Sessions.Count == 0)
        {
            AddSession();
        }

        OnPropertyChanged(nameof(TerminalOutput));
        OnPropertyChanged(nameof(CommandInput));
    }

    [RelayCommand]
    public void ToggleSplitView()
    {
        if (IsSplitView)
        {
            IsSplitView = false;
            SplitSession = null;
        }
        else
        {
            if (Sessions.Count > 1)
            {
                SplitSession = Sessions.FirstOrDefault(s => s != SelectedSession) ?? Sessions.Last();
                IsSplitView = true;
            }
            else
            {
                AddSession(SelectedSession?.ShellType ?? ShellType.PowerShell);
                SplitSession = SelectedSession;
                SelectedSession = Sessions.First();
                IsSplitView = true;
            }
        }
    }

    [RelayCommand]
    public void ToggleSearch()
    {
        IsSearchVisible = !IsSearchVisible;
        if (!IsSearchVisible)
        {
            SearchText = string.Empty;
            SearchMatchCount = 0;
        }
        else
        {
            UpdateSearchMatches();
        }
    }

    partial void OnSearchTextChanged(string value)
    {
        UpdateSearchMatches();
    }

    public void UpdateSearchMatches()
    {
        if (string.IsNullOrEmpty(SearchText) || SelectedSession == null || string.IsNullOrEmpty(SelectedSession.TerminalOutput))
        {
            SearchMatchCount = 0;
            return;
        }

        int count = 0;
        int idx = 0;
        while ((idx = SelectedSession.TerminalOutput.IndexOf(SearchText, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            count++;
            idx += SearchText.Length;
        }
        SearchMatchCount = count;
    }

    public void Restart(string? workingDirectory = null, string? shellProgram = null, string? arguments = null)
    {
        if (SelectedSession != null)
        {
            SelectedSession.Restart(workingDirectory);
        }
        else
        {
            AddSession(ShellType.PowerShell, shellProgram, workingDirectory);
        }
        OnPropertyChanged(nameof(TerminalOutput));
    }

    [RelayCommand]
    public void ResetSize() => ResetSizeRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    public void Minimize() => MinimizeRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    public async Task SendCommandAsync()
    {
        if (SelectedSession != null)
        {
            await SelectedSession.SendCommandAsync();
            OnPropertyChanged(nameof(TerminalOutput));
            OnPropertyChanged(nameof(CommandInput));
        }
    }

    public async Task ExecuteTextAsync(string text)
    {
        if (SelectedSession == null)
        {
            AddSession();
        }

        if (SelectedSession != null)
        {
            await SelectedSession.ExecuteTextAsync(text);
            OnPropertyChanged(nameof(TerminalOutput));
        }
    }

    [RelayCommand]
    public void ClearTerminal()
    {
        SelectedSession?.Clear();
        OnPropertyChanged(nameof(TerminalOutput));
    }

    public override bool OnClose()
    {
        foreach (var s in Sessions)
        {
            s.Dispose();
        }
        Sessions.Clear();
        return base.OnClose();
    }

    public void Dispose()
    {
        OnClose();
    }
}
