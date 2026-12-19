using System.IO;
using System.Text;
using System.Text.Json;
using Inspector.Engine;

namespace Inspector.Cli;

internal static class Program
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, MaxDepth = 256 };

    private static async Task<int> Main(string[] args)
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

        try
        {
            await RunAsync(options, cancellation.Token);
            return 0;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Console.Error.WriteLine("Inspection canceled.");
            return 130;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Inspection failed: {error.Message}");
            return 1;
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

        var files = SelectedFiles.Expand(options.Inputs, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var spoolDirectory = output is null ? Path.GetTempPath() : Path.GetDirectoryName(output)!;
        var temporary = Path.Combine(spoolDirectory, $".inspector-{Guid.NewGuid():N}.tmp");
        var fileOptions = FileOptions.Asynchronous | FileOptions.SequentialScan;
        if (output is null)
            fileOptions |= FileOptions.DeleteOnClose;
        var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, fileOptions);
        try
        {
            await using (stream)
            {
                if (options.Inventory)
                    await JsonSerializer.SerializeAsync(stream, NativeInspection.Inventory(files, cancellationToken),
                        Json, cancellationToken);
                else
                    await WriteInspectionAsync(stream, files, options, cancellationToken);
                await stream.WriteAsync("\n"u8.ToArray(), cancellationToken);

                cancellationToken.ThrowIfCancellationRequested();
                if (output is null)
                {
                    stream.Position = 0;
                    using var stdout = Console.OpenStandardOutput();
                    await stream.CopyToAsync(stdout, cancellationToken);
                }
            }

            if (output is not null)
                File.Move(temporary, output);
        }
        finally
        {
            if (output is not null)
                File.Delete(temporary);
        }
    }

    private static async Task WriteInspectionAsync(Stream stream, IReadOnlyList<SelectedFile> files,
        CommandLine options, CancellationToken token)
    {
        var candidates = NativeInspection.Resolve(files, options.Pair, token);
        if (candidates.Count == 1)
        {
            await JsonSerializer.SerializeAsync(stream, candidates[0].Inspect(options.Sha256, token), Json, token);
            return;
        }

        var reports = candidates.Select(candidate => candidate.Inspect(options.Sha256, token));
        await JsonSerializer.SerializeAsync(stream, reports, Json, token);
    }
}
