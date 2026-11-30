using System.Collections.Specialized;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using AgduBugdu.App.ViewModels.Tools;

namespace AgduBugdu.App.Views.Tools;

public partial class AiChatToolView : UserControl
{
    private AiChatToolViewModel? _hookedVm;

    public AiChatToolView()
    {
        InitializeComponent();

        DataContextChanged += (_, _) =>
        {
            if (_hookedVm != null)
            {
                _hookedVm.Messages.CollectionChanged -= OnMessagesCollectionChanged;
                _hookedVm = null;
            }

            if (DataContext is AiChatToolViewModel vm)
            {
                _hookedVm = vm;
                _hookedVm.Messages.CollectionChanged += OnMessagesCollectionChanged;
            }
        };

        PromptBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            {
                if (DataContext is AiChatToolViewModel vm && !vm.IsSending)
                {
                    _ = vm.SendMessageAsync();
                    e.Handled = true;
                }
            }
        };
    }

    private void OnMessagesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        Dispatcher.UIThread.Post(() => MessagesScrollViewer?.ScrollToEnd(), DispatcherPriority.Background);
    }
}
