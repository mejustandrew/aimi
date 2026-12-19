using System.IO;
using Microsoft.Web.WebView2.Core;

namespace Inspector.Engine;

public sealed class BrowserHost
{
    public const string Origin = "https://inspector.local";
    public const string CliPage = Origin + "/__cli.html";
    private static readonly string AssetDirectory = Path.Combine(AppContext.BaseDirectory, "web");

    public static Task<CoreWebView2Environment> CreateEnvironmentAsync(bool console)
    {
        var entry = console ? "__cli.html" : "index.html";
        if (!File.Exists(Path.Combine(AssetDirectory, entry)))
            throw new FileNotFoundException("The bundled inspector assets are missing. Rebuild the desktop assets.");

        var profile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AI Model Inspector", console ? "CLI" : "Desktop");
        return CoreWebView2Environment.CreateAsync(userDataFolder: profile);
    }

    public static void Configure(CoreWebView2 browser, Action<Uri>? openExternal = null,
        Func<Uri, bool>? handlePageLink = null)
    {
        var routes = Directory.EnumerateFiles(AssetDirectory, "*.html", SearchOption.AllDirectories)
            .Select(file => "/" + Path.GetRelativePath(AssetDirectory, file).Replace('\\', '/'))
            .Where(file => file != "/__cli.html")
            .ToDictionary(file => file.EndsWith("/index.html", StringComparison.Ordinal)
                ? file[..^"/index.html".Length]
                : file[..^".html".Length]);

        browser.Settings.AreHostObjectsAllowed = false;
        browser.Settings.AreDevToolsEnabled = false;
        browser.Settings.IsWebMessageEnabled = openExternal is null;
        browser.SetVirtualHostNameToFolderMapping(
            "inspector.local", AssetDirectory, CoreWebView2HostResourceAccessKind.Deny);

        browser.NavigationStarting += async (_, args) =>
        {
            if (!Uri.TryCreate(args.Uri, UriKind.Absolute, out var uri) || !IsLocal(uri))
            {
                args.Cancel = true;
                if (args.IsUserInitiated && uri is not null && IsWebUrl(uri))
                    openExternal?.Invoke(uri);
                return;
            }

            if (openExternal is null)
                return;

            var page = routes.TryGetValue(uri.AbsolutePath.TrimEnd('/'), out var target)
                ? new UriBuilder(uri) { Path = target }.Uri
                : uri;
            if (args.IsUserInitiated && handlePageLink?.Invoke(page) == true)
            {
                args.Cancel = true;
                return;
            }

            if (page == uri)
                return;
            args.Cancel = true;
            await Task.Yield();
            browser.Navigate(page.AbsoluteUri);
        };
        browser.NewWindowRequested += (_, args) =>
        {
            args.Handled = true;
            if (args.IsUserInitiated && Uri.TryCreate(args.Uri, UriKind.Absolute, out var uri) && IsWebUrl(uri))
                openExternal?.Invoke(uri);
        };
        browser.FrameNavigationStarting += (_, args) => args.Cancel = true;
        browser.AddWebResourceRequestedFilter("https://*/*", CoreWebView2WebResourceContext.All);
        browser.AddWebResourceRequestedFilter("http://*/*", CoreWebView2WebResourceContext.All);
        browser.WebResourceRequested += (_, args) =>
        {
            if (!Uri.TryCreate(args.Request.Uri, UriKind.Absolute, out var uri) || !IsLocal(uri))
                args.Response = browser.Environment.CreateWebResourceResponse(null, 403, "Forbidden", "");
        };
    }

    private static bool IsWebUrl(Uri uri) => uri.Scheme is "http" or "https";

    private static bool IsLocal(Uri uri) =>
        uri.Scheme == "https" && uri.Host == "inspector.local" && uri.IsDefaultPort;
}
