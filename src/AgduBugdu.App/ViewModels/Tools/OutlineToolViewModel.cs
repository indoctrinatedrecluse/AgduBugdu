using System;
using System.Collections.ObjectModel;
using System.IO;
using AgduBugdu.Core.Symbols;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dock.Model.Mvvm.Controls;

namespace AgduBugdu.App.ViewModels.Tools;

public partial class OutlineToolViewModel : Tool
{
    [ObservableProperty]
    private string _activeFileName = "No Document";

    [ObservableProperty]
    private string _filterQuery = string.Empty;

    public ObservableCollection<CodeSymbol> AllSymbols { get; } = new();
    public ObservableCollection<CodeSymbol> FilteredSymbols { get; } = new();

    public event EventHandler<CodeSymbol>? SymbolSelected;

    public OutlineToolViewModel()
    {
        Id = "Outline";
        Title = "Outline";
    }

    public void UpdateSymbols(string? filePath, string? content)
    {
        AllSymbols.Clear();
        FilteredSymbols.Clear();

        if (string.IsNullOrWhiteSpace(filePath) || string.IsNullOrWhiteSpace(content))
        {
            ActiveFileName = "No Document";
            return;
        }

        ActiveFileName = Path.GetFileName(filePath);
        var parsed = CodeSymbolParser.ParseSymbols(content, filePath);
        foreach (var sym in parsed)
        {
            AllSymbols.Add(sym);
        }

        ApplyFilter();
    }

    partial void OnFilterQueryChanged(string value)
    {
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        FilteredSymbols.Clear();
        string q = (FilterQuery ?? string.Empty).Trim().ToLowerInvariant();

        foreach (var sym in AllSymbols)
        {
            if (string.IsNullOrEmpty(q) ||
                sym.Name.ToLowerInvariant().Contains(q) ||
                sym.Kind.ToString().ToLowerInvariant().Contains(q) ||
                sym.Signature.ToLowerInvariant().Contains(q))
            {
                FilteredSymbols.Add(sym);
            }
        }
    }

    [RelayCommand]
    public void SelectSymbol(CodeSymbol? symbol)
    {
        if (symbol != null)
        {
            SymbolSelected?.Invoke(this, symbol);
        }
    }
}
