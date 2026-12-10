using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using Inspector.Engine;

namespace Inspector.Gui;

public partial class MainWindow : Window
{
    public MainWindow() => InitializeComponent();

    private async void StartInspector(object sender, RoutedEventArgs args)
    {
        try
        {
            var environment = await BrowserHost.CreateEnvironmentAsync(console: false);
            await InspectorView.EnsureCoreWebView2Async(environment);
            var browser = InspectorView.CoreWebView2;
            BrowserHost.Configure(browser, OpenExternal);
            browser.Navigate(BrowserHost.Origin + "/index.html");
            InspectorView.Visibility = Visibility.Visible;
            Status.Visibility = Visibility.Collapsed;
        }
        catch (Exception error)
        {
            Status.Text = $"Could not start AI Model Inspector. {error.Message}";
        }
    }

    private void OpenExternal(Uri uri)
    {
        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true })?.Dispose();
        }
        catch (Win32Exception error)
        {
            MessageBox.Show(this, error.Message, "Could not open link");
        }
    }

    protected override void OnClosed(EventArgs args)
    {
        InspectorView.Dispose();
        base.OnClosed(args);
    }
}
