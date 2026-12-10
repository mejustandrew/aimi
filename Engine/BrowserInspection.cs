using System.IO;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace Inspector.Engine;

public sealed record GgufPair(string ModelPath, string ProjectorPath);

public static class BrowserInspection
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task RunAsync(
        IntPtr parentWindow, IReadOnlyList<SelectedFile> files, bool inventory, bool sha256,
        GgufPair? ggufPair, TextWriter output, CancellationToken cancellationToken)
    {
        var environment = await BrowserHost.CreateEnvironmentAsync(console: true).WaitAsync(cancellationToken);
        var controller = await environment.CreateCoreWebView2ControllerAsync(parentWindow).WaitAsync(cancellationToken);
        try
        {
            controller.IsVisible = false;
            var browser = controller.CoreWebView2;
            BrowserHost.Configure(browser);

            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var report = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Fail(Exception error)
            {
                if (!ready.TrySetException(error))
                    report.TrySetException(error);
            }

            browser.NavigationCompleted += (_, args) =>
            {
                if (!args.IsSuccess)
                    Fail(new InvalidOperationException($"The inspection page failed to load ({args.WebErrorStatus})."));
            };
            browser.ProcessFailed += (_, args) =>
                Fail(new InvalidOperationException($"The browser process failed ({args.ProcessFailedKind})."));
            browser.WebMessageReceived += async (sender, args) =>
            {
                if (args.Source != BrowserHost.CliPage)
                    return;

                try
                {
                    var json = args.WebMessageAsJson;
                    if (json.StartsWith('"'))
                    {
                        var chunk = args.TryGetWebMessageAsString();
                        await output.WriteAsync(chunk.AsMemory(), cancellationToken);
                        browser.PostWebMessageAsString("next");
                        return;
                    }

                    using var message = JsonDocument.Parse(json);
                    var value = message.RootElement;
                    if (value.TryGetProperty("ready", out _))
                        ready.TrySetResult();
                    else if (value.TryGetProperty("error", out var error))
                        Fail(new InvalidOperationException(error.GetString() ?? "Inspection failed."));
                    else if (value.TryGetProperty("complete", out _))
                        report.TrySetResult();
                    else
                        Fail(new JsonException("The inspection page returned an invalid response."));
                }
                catch (Exception error)
                {
                    Fail(error);
                }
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
            await report.Task.WaitAsync(cancellationToken);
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
