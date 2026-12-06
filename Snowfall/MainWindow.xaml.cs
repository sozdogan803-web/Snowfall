using System.ComponentModel;
using System.Windows;

namespace Snowfall;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Zoom_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        // A borderless maximized window overhangs the screen by the resize border; pad it back in.
        Root.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        var app = (App)Application.Current;
        if (app.IsQuitting) return;
        if (app.ShouldHideOnClose)
        {
            // Fans keep being controlled from the tray.
            e.Cancel = true;
            Hide();
        }
        else if (!e.Cancel)
        {
            e.Cancel = true;
            Dispatcher.BeginInvoke(app.Quit);
        }
    }
}
