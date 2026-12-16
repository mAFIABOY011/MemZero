using System.Windows;
using System.Windows.Input;

namespace MemZero.Views;

public partial class MiniMonitorWindow : Window
{
    public MiniMonitorWindow(object dataContext)
    {
        InitializeComponent();
        DataContext = dataContext;
        Left = SystemParameters.WorkArea.Right - Width - 18;
        Top = SystemParameters.WorkArea.Bottom - Height - 18;
    }

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
            DragMove();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Hide();
}
