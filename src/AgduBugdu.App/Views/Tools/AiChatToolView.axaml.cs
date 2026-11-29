using Avalonia.Controls;
using Avalonia.Input;
using AgduBugdu.App.ViewModels.Tools;

namespace AgduBugdu.App.Views.Tools;

public partial class AiChatToolView : UserControl
{
    public AiChatToolView()
    {
        InitializeComponent();
        PromptBox.KeyDown += (s, e) =>
        {
            if (e.Key == Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            {
                if (DataContext is AiChatToolViewModel vm)
                {
                    _ = vm.SendMessageAsync();
                    e.Handled = true;
                }
            }
        };
    }
}
