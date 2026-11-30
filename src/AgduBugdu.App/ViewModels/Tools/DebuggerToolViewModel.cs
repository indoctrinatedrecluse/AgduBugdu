using System;
using System.Threading.Tasks;
using AgduBugdu.Plugin.Debugger;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dock.Model.Mvvm.Controls;

namespace AgduBugdu.App.ViewModels.Tools;

public partial class DebuggerToolViewModel : Tool
{
    private DebuggerViewModel? _model;

    public event EventHandler? ResetSizeRequested;
    public event EventHandler? MinimizeRequested;

    [ObservableProperty]
    private string _formattedContent = "Debugger ready. Set breakpoints in any file with F9 and press Start (F5).";

    [ObservableProperty]
    private string _statusText = "Idle";

    public DebuggerToolViewModel()
    {
        Id = "Debugger";
        Title = "Run & Debug";
    }

    public void AttachModel(DebuggerViewModel model)
    {
        _model = model;
        _model.StateChanged += (s, e) =>
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(UpdateContent);
        };
        UpdateContent();
    }

    [RelayCommand]
    public async Task StartOrContinueAsync()
    {
        if (_model != null) await _model.StartOrContinueAsync();
    }

    [RelayCommand]
    public async Task StepOverAsync()
    {
        if (_model != null) await _model.StepOverAsync();
    }

    [RelayCommand]
    public async Task StepIntoAsync()
    {
        if (_model != null) await _model.StepIntoAsync();
    }

    [RelayCommand]
    public async Task PauseAsync()
    {
        if (_model != null) await _model.PauseAsync();
    }

    [RelayCommand]
    public async Task StopAsync()
    {
        if (_model != null) await _model.StopAsync();
    }

    [RelayCommand]
    public async Task RestartAsync()
    {
        if (_model != null) await _model.RestartAsync();
    }

    [RelayCommand]
    public void ClearBreakpoints()
    {
        _model?.ClearBreakpoints();
    }

    [RelayCommand]
    public void ResetSize()
    {
        ResetSizeRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    public void Minimize()
    {
        MinimizeRequested?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateContent()
    {
        if (_model != null)
        {
            StatusText = _model.StatusText;
            FormattedContent = _model.ToFormattedSummary();
        }
    }
}
