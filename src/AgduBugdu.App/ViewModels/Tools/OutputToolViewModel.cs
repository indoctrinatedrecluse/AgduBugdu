using System;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dock.Model.Mvvm.Controls;

namespace AgduBugdu.App.ViewModels.Tools;

public partial class OutputToolViewModel : Tool
{
    public event EventHandler? ResetSizeRequested;
    public event EventHandler? MinimizeRequested;

    [ObservableProperty]
    private string _outputText = "[System] AgduBugdu IDE initialized.\n[Extensibility] Extension subsystem ready.\n";

    public OutputToolViewModel()
    {
        Id = "Output";
        Title = "Output";
    }

    public void AppendLog(string message, string level = "Info")
    {
        void Action() => OutputText += $"[{DateTime.Now:HH:mm:ss}] [{level}] {message}{Environment.NewLine}";
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            Action();
        }
        else
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(Action);
        }
    }

    [RelayCommand]
    public void Clear()
    {
        OutputText = string.Empty;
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
}
