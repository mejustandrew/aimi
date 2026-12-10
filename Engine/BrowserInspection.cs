using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace Inspector.Engine;

public sealed record GgufPair(string ModelPath, string ProjectorPath);

public static class BrowserInspection
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task<string> RunAsync(
        IntPtr parentWindow, IReadOnlyList<SelectedFile> files, bool inventory, bool sha256,
        GgufPair? ggufPair, CancellationToken cancellationToken)
    {
        var environment = await BrowserHost.CreateEnvironmentAsync(console: true).WaitAsync(cancellationToken);
        var controller = await environment.CreateCoreWebView2ControllerAsync(parentWindow).WaitAsync(cancellationToken);
        try
        {
            controller.IsVisible = false;
            var browser = controller.CoreWebView2;
            BrowserHost.Configure(browser);

            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var report = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Fail(string message)
            {
                var error = new InvalidOperationException(message);
                if (!ready.TrySetException(error))
                    report.TrySetException(error);
            }

            browser.NavigationCompleted += (_, args) =>
            {
                if (!args.IsSuccess)
                    Fail($"The inspection page failed to load ({args.WebErrorStatus}).");
            };
            browser.ProcessFailed += (_, args) => Fail($"The browser process failed ({args.ProcessFailedKind}).");
            browser.WebMessageReceived += (sender, args) =>
            {
                if (args.Source != BrowserHost.CliPage)
                    return;

                using var message = JsonDocument.Parse(args.WebMessageAsJson);
                var value = message.RootElement;
                if (value.TryGetProperty("ready", out _))
                    ready.TrySetResult();
                else if (value.TryGetProperty("error", out var error))
                    Fail(error.GetString() ?? "Inspection failed.");
                else if (value.TryGetProperty("report", out var result) && result.GetString() is { } json)
                    report.TrySetResult(json);
                else
                    Fail("The inspection page returned an invalid response.");
            };

            browser.Navigate(BrowserHost.CliPage);
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);

            // Chromium provides ordinary File objects and implements the parsers' byte-range reads.
            await SetFileInputAsync(browser, files).WaitAsync(cancellationToken);
            browser.PostWebMessageAsJson(JsonSerializer.Serialize(new
            {
                files = files.Select(file => new { file.Name, file.Path }),
                inventory,
                sha256,
                ggufPair,
            }, Json));
            return await report.Task.WaitAsync(cancellationToken);
        }
        finally
        {
            controller.Close();
        }
    }

    private static async Task SetFileInputAsync(CoreWebView2 browser, IReadOnlyList<SelectedFile> files)
    {
        using var document = JsonDocument.Parse(await browser.CallDevToolsProtocolMethodAsync("DOM.getDocument", "{}"));
        var root = document.RootElement.GetProperty("root").GetProperty("nodeId").GetInt32();
        var findInput = JsonSerializer.Serialize(new { nodeId = root, selector = "#models" });
        using var input = JsonDocument.Parse(await browser.CallDevToolsProtocolMethodAsync("DOM.querySelector", findInput));
        var nodeId = input.RootElement.GetProperty("nodeId").GetInt32();
        var selection = JsonSerializer.Serialize(new { nodeId, files = files.Select(file => file.FullPath) });
        await browser.CallDevToolsProtocolMethodAsync("DOM.setFileInputFiles", selection);
    }
}
