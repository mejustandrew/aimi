using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using Inspector.Engine;
using Microsoft.Win32;

namespace Inspector.Gui;

public partial class ModelPicker : UserControl
{
    private sealed class PickerResult(string label, JsonElement report, NativeModelSelection? candidate = null)
    {
        public string Label { get; } = label;
        public JsonElement Report { get; set; } = report;
        internal NativeModelSelection? Candidate { get; } = candidate;
        internal string? HashFile => Candidate is { Files.Count: 1, Format: "gguf" or "onnx" } &&
            Report.Field("status").Text() is "complete" or "partial" ? Candidate.Primary.FullPath : null;
    }

    private CancellationTokenSource? work;
    private CancellationTokenSource? selectionWork;

    public event EventHandler? SelectionChanged;

    public ModelPicker() => InitializeComponent();

    public string Label
    {
        get => PickerLabel.Text;
        set => PickerLabel.Text = value;
    }

    public bool SupportsInventory
    {
        get => InventoryButton.Visibility == Visibility.Visible;
        set => InventoryButton.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
    }

    public JsonElement SelectedReport => (Results.SelectedItem as PickerResult)?.Report ?? default;

    private async void OpenFiles(object sender, RoutedEventArgs args)
    {
        var picker = new OpenFileDialog { Filter = "All files (*.*)|*.*", Multiselect = true };
        if (picker.ShowDialog() == true)
            await LoadAsync(picker.FileNames);
    }

    private async void OpenFolder(object sender, RoutedEventArgs args)
    {
        var picker = new OpenFolderDialog { Title = "Open model folder" };
        if (picker.ShowDialog() == true)
            await LoadAsync([picker.FolderName]);
    }

    private async void OpenInventory(object sender, RoutedEventArgs args)
    {
        var picker = new OpenFolderDialog { Title = "Open folder for inventory" };
        if (picker.ShowDialog() == true)
            await LoadAsync([picker.FolderName], inventory: true);
    }

    private async void ChoosePair(object sender, RoutedEventArgs args)
    {
        const string filter = "GGUF models (*.gguf)|*.gguf|All files (*.*)|*.*";
        var model = new OpenFileDialog { Title = "Select the GGUF language model", Filter = filter };
        if (model.ShowDialog() != true)
            return;
        var projector = new OpenFileDialog { Title = "Select the GGUF projector", Filter = filter };
        if (projector.ShowDialog() == true)
            await LoadAsync([model.FileName, projector.FileName], pairPaths: (model.FileName, projector.FileName));
    }

    private void CheckDrop(object sender, DragEventArgs args)
    {
        args.Effects = args.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        args.Handled = true;
    }

    private async void DropFiles(object sender, DragEventArgs args)
    {
        if (args.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } paths)
        {
            args.Handled = true;
            await LoadAsync(paths, inventory: SupportsInventory && paths.Length == 1 && Directory.Exists(paths[0]));
        }
    }

    private async Task LoadAsync(string[] paths, bool inventory = false, (string Model, string Projector)? pairPaths = null)
    {
        var request = BeginWork(inventory ? "Reading folder inventory…" : "Inspecting model metadata…");
        using (request)
        {
            try
            {
                var loaded = await Task.Run(() =>
                {
                    var files = SelectedFiles.Expand(paths, request.Token);
                    if (inventory)
                    {
                        var report = JsonSerializer.SerializeToElement(NativeInspection.Inventory(files, request.Token), MainWindow.ReportData);
                        return new[] { new PickerResult(Path.GetFileName(Path.TrimEndingDirectorySeparator(paths[0])), report) };
                    }

                    GgufPair? pair = pairPaths is { } explicitPair ? new GgufPair(
                        files.First(file => SameFile(file.FullPath, explicitPair.Model)).Path,
                        files.First(file => SameFile(file.FullPath, explicitPair.Projector)).Path) : null;
                    var candidates = NativeInspection.Resolve(files, pair, request.Token);
                    return candidates.Select((candidate, index) => new PickerResult(candidate.Primary.Path,
                        index == 0 ? InspectCandidate(candidate, request.Token) : default, candidate)).ToArray();
                }, request.Token);
                if (request.IsCancellationRequested)
                    return;
                Results.ItemsSource = loaded;
                Results.Visibility = loaded.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
                Results.SelectedIndex = 0;
                ClearButton.IsEnabled = true;
                Status.Text = loaded.Length == 1 ? StatusText(loaded[0]) : $"{loaded.Length:N0} models found";
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested)
            {
                if (work == request)
                    Status.Text = "Inspection canceled.";
            }
            catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or InvalidOperationException or
                                          UnauthorizedAccessException or JsonException or OverflowException)
            {
                if (work == request)
                    Status.Text = error.Message;
            }
            finally
            {
                EndWork(request);
            }
        }
    }

    private static bool SameFile(string first, string second) =>
        Path.GetFullPath(first).Equals(Path.GetFullPath(second), StringComparison.OrdinalIgnoreCase);

    private static JsonElement InspectCandidate(NativeModelSelection candidate, CancellationToken token)
    {
        try
        {
            return JsonSerializer.SerializeToElement(candidate.Inspect(false, token), MainWindow.ReportData);
        }
        catch (InvalidDataException error)
        {
            return JsonSerializer.SerializeToElement(new
            {
                format = candidate.Format,
                status = "failed",
                warnings = new[] { new { code = "inspection.failed", message = error.Message } },
            });
        }
    }

    private static string StatusText(PickerResult item) => item.Report.Field("status").Text() == "failed"
        ? item.Label + " (inspection failed)" : item.Label;

    private async void SelectReport(object sender, SelectionChangedEventArgs args)
    {
        selectionWork?.Cancel();
        UpdateActions();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
        if (Results.SelectedItem is not PickerResult selected)
            return;
        if (selected.Candidate is not { } candidate || selected.Report.ValueKind != JsonValueKind.Undefined)
        {
            Status.Text = StatusText(selected);
            return;
        }

        using var request = BeginWork("Inspecting selected model metadata…");
        selectionWork = request;
        try
        {
            var report = await Task.Run(() => InspectCandidate(candidate, request.Token), request.Token);
            if (request.IsCancellationRequested)
                return;
            selected.Report = report;
            Status.Text = StatusText(selected);
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            if (work == request)
                Status.Text = "Inspection canceled.";
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            if (work == request)
                Status.Text = error.Message;
        }
        finally
        {
            if (selectionWork == request)
                selectionWork = null;
            EndWork(request);
        }
    }

    private CancellationTokenSource BeginWork(string message)
    {
        work?.Cancel();
        work = new CancellationTokenSource();
        Status.Text = message;
        UpdateActions();
        return work;
    }

    private void EndWork(CancellationTokenSource request)
    {
        if (work != request)
            return;
        work = null;
        UpdateActions();
    }

    private void UpdateActions()
    {
        var selected = Results.SelectedItem as PickerResult;
        HashButton.Visibility = selected?.HashFile is not null &&
            selected.Report.Field("fileHash").ValueKind == JsonValueKind.Undefined ? Visibility.Visible : Visibility.Collapsed;
        HashButton.IsEnabled = work is null;
        CancelButton.Visibility = work is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void CalculateHash(object sender, RoutedEventArgs args)
    {
        if (Results.SelectedItem is not PickerResult { HashFile: string path } selected)
            return;
        var request = BeginWork("Reading file to calculate SHA-256…");
        using (request)
        {
            try
            {
                var fingerprint = await Task.Run(() => NativeInspection.Fingerprint(path, request.Token), request.Token);
                if (request.IsCancellationRequested)
                    return;
                var updated = JsonNode.Parse(selected.Report.GetRawText(), documentOptions: new() { MaxDepth = 256 })!.AsObject();
                updated["fileHash"] = JsonSerializer.SerializeToNode(fingerprint);
                selected.Report = JsonSerializer.SerializeToElement(updated, MainWindow.ReportData);
                if (Results.SelectedItem == selected)
                    SelectionChanged?.Invoke(this, EventArgs.Empty);
                Status.Text = "SHA-256 calculated.";
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested)
            {
                if (work == request)
                    Status.Text = "SHA-256 canceled.";
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (work == request)
                    Status.Text = error.Message;
            }
            finally
            {
                EndWork(request);
            }
        }
    }

    public void Cancel() => work?.Cancel();

    private void CancelWork(object sender, RoutedEventArgs args) => Cancel();

    private void ClearSelection(object sender, RoutedEventArgs args)
    {
        Cancel();
        work = null;
        Results.ItemsSource = null;
        Results.Visibility = Visibility.Collapsed;
        ClearButton.IsEnabled = false;
        Status.Text = "You can also drop files or a folder here.";
        UpdateActions();
    }
}
