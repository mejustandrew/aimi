using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Windows;
using Inspector.Engine;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Inspector.Gui;

public partial class MainWindow : Window
{
    private readonly Dictionary<string, WebView2> tabs;
    private WebView2? activeView;
    private Task? otherPageInitialization;
    private bool closed;

    public MainWindow()
    {
        InitializeComponent();
        tabs = new()
        {
            ["/index.html"] = InspectorView,
            ["/compare.html"] = CompareView,
            ["/samples/index.html"] = SamplesView,
        };
    }

    private async void StartInspector(object sender, RoutedEventArgs args)
    {
        try
        {
            var environment = await BrowserHost.CreateEnvironmentAsync(console: false);
            if (closed)
                return;

            await Task.WhenAll(tabs.Select(tab => LoadTabAsync(tab.Value, environment, tab.Key)));

            if (!closed)
            {
                ShowView(InspectorView);
                Status.Visibility = Visibility.Collapsed;
            }
        }
        catch (Exception error)
        {
            Status.Text = $"Could not start AI Model Inspector. {error.Message}";
        }
    }

    private async Task LoadTabAsync(WebView2 view, CoreWebView2Environment environment, string path)
    {
        await InitializeViewAsync(view, environment);
        if (closed)
            return;

        var browser = view.CoreWebView2;
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void CompleteNavigation(object? sender, CoreWebView2NavigationCompletedEventArgs args)
        {
            if (args.IsSuccess)
                loaded.TrySetResult();
            else
                loaded.TrySetException(new InvalidOperationException($"Could not load {path} ({args.WebErrorStatus})."));
        }

        browser.NavigationCompleted += CompleteNavigation;
        try
        {
            browser.Navigate(BrowserHost.Origin + path);
            await loaded.Task;
        }
        finally
        {
            browser.NavigationCompleted -= CompleteNavigation;
        }
    }

    private async Task InitializeViewAsync(WebView2 view, CoreWebView2Environment environment)
    {
        await view.EnsureCoreWebView2Async(environment);
        if (!closed)
            BrowserHost.Configure(view.CoreWebView2, OpenExternal, uri => FollowPageLink(view, uri));
    }

    private bool FollowPageLink(WebView2 source, Uri page)
    {
        // WebView2 also marks the initial host navigations as user initiated.
        if (activeView is null)
            return false;

        if (tabs.TryGetValue(page.AbsolutePath, out var tab) && page.Query.Length == 0)
        {
            ShowView(tab);
            if (page.Fragment.Length > 0)
                _ = ScrollToFragmentAsync(tab, page.Fragment);
            return true;
        }

        if (source == OtherPageView)
            return false;

        _ = OpenOtherPageAsync(source, page);
        return true;
    }

    private static async Task ScrollToFragmentAsync(WebView2 view, string fragment)
    {
        var hash = JsonSerializer.Serialize(fragment);
        await view.ExecuteScriptAsync($$"""
            if (location.hash === {{hash}}) {
                document.getElementById(decodeURIComponent(location.hash.slice(1)))?.scrollIntoView();
            } else {
                location.hash = {{hash}};
            }
            """);
    }

    private async Task OpenOtherPageAsync(WebView2 source, Uri page)
    {
        try
        {
            otherPageInitialization ??= InitializeViewAsync(OtherPageView, source.CoreWebView2.Environment);
            await otherPageInitialization;
            if (closed || activeView != source)
                return;

            OtherPageView.CoreWebView2.Navigate(page.AbsoluteUri);
            ShowView(OtherPageView);
        }
        catch (Exception error)
        {
            if (!closed)
                MessageBox.Show(this, error.Message, "Could not open page");
        }
    }

    private void ShowView(WebView2 view)
    {
        if (view == activeView)
            return;

        if (activeView is not null)
            activeView.Visibility = Visibility.Hidden;
        activeView = view;
        view.Visibility = Visibility.Visible;
        view.Focus();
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
        closed = true;
        foreach (var tab in tabs.Values)
            tab.Dispose();
        OtherPageView.Dispose();
        base.OnClosed(args);
    }
}
