using System.IO;
using System.Text;
using System.Windows.Interop;
using System.Windows.Threading;
using Inspector.Engine;

namespace Inspector.Cli;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        if (args.Length == 0 || args is ["--help" or "-h"] ||
            args is ["inspect" or "inventory", "--help" or "-h"])
        {
            Console.WriteLine(CommandLine.Help);
            return 0;
        }

        CommandLine options;
        try
        {
            options = CommandLine.Parse(args);
        }
        catch (ArgumentException error)
        {
            Console.Error.WriteLine($"{error.Message} See --help for usage.");
            return 2;
        }

        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };
        Console.CancelKeyPress += cancel;

        var status = 1;
        var dispatcher = Dispatcher.CurrentDispatcher;
        dispatcher.BeginInvoke(async () =>
        {
            try
            {
                await RunAsync(options, cancellation.Token);
                status = 0;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                Console.Error.WriteLine("Inspection canceled.");
                status = 130;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine($"Inspection failed: {error.Message}");
            }
            finally
            {
                dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
            }
        });

        try
        {
            Dispatcher.Run();
            return status;
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
        }
    }

    private static async Task RunAsync(CommandLine options, CancellationToken cancellationToken)
    {
        var output = options.Output is null ? null : Path.GetFullPath(options.Output);
        if (output is not null)
        {
            if (File.Exists(output) || Directory.Exists(output))
                throw new IOException($"Output already exists: {output}");
            if (!Directory.Exists(Path.GetDirectoryName(output)))
                throw new DirectoryNotFoundException($"The destination directory does not exist: {output}");
        }

        var files = SelectedFiles.Expand(options.Inputs);
        cancellationToken.ThrowIfCancellationRequested();
        // WebView2 needs an HWND and a dispatcher. A hidden popup supplies both without opening a GUI.
        using var window = new HwndSource(new HwndSourceParameters("AI Model Inspector CLI")
        {
            Width = 1,
            Height = 1,
            WindowStyle = unchecked((int)0x80000000), // WS_POPUP without WS_VISIBLE
        });
        var report = await BrowserInspection.RunAsync(
            window.Handle, files, options.Inventory, options.Sha256, options.Pair, cancellationToken);

        if (output is null)
            await Console.Out.WriteLineAsync(report.AsMemory(), cancellationToken);
        else
            await WriteReportAsync(output, report, cancellationToken);
    }

    private static async Task WriteReportAsync(string destination, string report, CancellationToken cancellationToken)
    {
        var temporary = Path.Combine(Path.GetDirectoryName(destination)!, $".inspector-{Guid.NewGuid():N}.tmp");
        var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            await using (stream)
            await using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                await writer.WriteLineAsync(report.AsMemory(), cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, destination);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
