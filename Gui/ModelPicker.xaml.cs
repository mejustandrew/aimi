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

    internal sealed record InputSelection(string[] Paths, bool Inventory, (string Model, string Projector)? PairPaths)
    {
        internal string? PreferredModel { get; init; }
        internal GgufPair? ResolvedPair { get; init; }
        internal bool IsFolder { get; init; }
        public string InputPath => string.Join(Environment.NewLine, Paths);
        public string Title => Path.GetFileName(Path.TrimEndingDirectorySeparator(IsFolder ? Paths[0] : PreferredModel ?? Paths[0])) is { Length: > 0 } name
            ? name : Paths[0];
        public string Icon => IsFolder ? "\uE8B7" : "\uE7C3";

        internal string Command(bool fingerprint)
        {
            var arguments = new List<string> { "ai-model-inspector-cli", Inventory ? "inventory" : "inspect" };
            if (ResolvedPair is { } pair)
                arguments.AddRange(["--model", Quote(pair.ModelPath), "--projector", Quote(pair.ProjectorPath)]);
            if (fingerprint)
                arguments.Add("--sha256");
            arguments.Add("--");
            arguments.AddRange(Paths.Select(Quote));
            return string.Join(" ", arguments);
        }

        private static string Quote(string value) =>
            "'" + value.Replace("'", "''").Replace("‘", "‘‘").Replace("’", "’’").Replace("‚", "‚‚").Replace("‛", "‛‛") + "'";
    }

    private InputSelection? input;
    private CancellationTokenSource? work;
    private CancellationTokenSource? selectionWork;

    public event EventHandler? SelectionChanged;

    public ModelPicker()
    {
        InitializeComponent();
        ExplorerLayout = false;
    }

    public string Label
    {
        get => PickerLabel.Text;
        set => PickerLabel.Text = value;
    }

    public bool ExplorerLayout
    {
        get;
        set
        {
            field = value;
            Status.Text = value ? "" : "You can also drop files or a folder here.";
            UpdateActions();
        }
    }

    public JsonElement SelectedReport => (Results.SelectedItem as PickerResult)?.Report ?? default;

    internal InputSelection? Selection => input is { } selection && Results.SelectedItem is PickerResult result
        ? selection with { PreferredModel = result.Candidate?.Primary.FullPath }
        : null;

    internal string? ReportName => Results.SelectedItem is PickerResult result
        ? result.Candidate?.Primary.Name ?? result.Label : null;

    internal string? ReportPath => (Results.SelectedItem as PickerResult)?.Candidate?.Primary.FullPath ?? input?.InputPath;

    internal Task ReopenAsync(InputSelection selection) => LoadAsync(selection.Paths, selection.Inventory, selection.PairPaths, selection.PreferredModel);

    private async void OpenFiles(object sender, RoutedEventArgs args)
    {
        var picker = new OpenFileDialog { Filter = "All files (*.*)|*.*", Multiselect = true };
        if (picker.ShowDialog() == true)
            await LoadAsync(picker.FileNames);
    }

    private async void OpenFolder(object sender, RoutedEventArgs args) => await PickFolderAsync(ExplorerLayout);

    internal async Task PickFolderAsync(bool inventory)
    {
        var picker = new OpenFolderDialog { Title = inventory ? "Open folder for inventory" : "Open model folder" };
        if (picker.ShowDialog() == true)
            await LoadAsync([picker.FolderName], inventory);
    }

    private async void ChoosePair(object sender, RoutedEventArgs args) => await PickPairAsync();

    internal async Task PickPairAsync()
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
            await LoadAsync(paths, inventory: ExplorerLayout && paths.Length == 1 && Directory.Exists(paths[0]));
        }
    }

    private async Task LoadAsync(string[] paths, bool inventory = false, (string Model, string Projector)? pairPaths = null, string? preferredModel = null)
    {
        var request = BeginWork(inventory ? "Reading folder inventory…" : "Inspecting model metadata…");
        using (request)
        {
            try
            {
                var (selection, loaded, selectedIndex) = await Task.Run(() =>
                {
                    paths = paths.Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))).ToArray();
                    var files = SelectedFiles.Expand(paths, request.Token);
                    var selection = new InputSelection(paths, inventory, pairPaths)
                    {
                        IsFolder = paths.Length == 1 && Directory.Exists(paths[0]),
                    };
                    if (inventory)
                    {
                        var report = JsonSerializer.SerializeToElement(NativeInspection.Inventory(files, request.Token), MainWindow.ReportData);
                        return (selection, new[] { new PickerResult(selection.Title, report) }, 0);
                    }

                    GgufPair? pair = pairPaths is { } explicitPair ? new GgufPair(
                        files.First(file => SameFile(file.FullPath, explicitPair.Model)).Path,
                        files.First(file => SameFile(file.FullPath, explicitPair.Projector)).Path) : null;
                    var candidates = NativeInspection.Resolve(files, pair, request.Token);
                    var preferredIndex = preferredModel is null ? 0 : candidates.ToList().FindIndex(candidate =>
                        candidate.Primary.FullPath.Equals(preferredModel, StringComparison.OrdinalIgnoreCase));
                    var selectedIndex = Math.Max(0, preferredIndex);
                    var results = candidates.Select((candidate, index) => new PickerResult(candidate.Primary.Path,
                        index == selectedIndex ? InspectCandidate(candidate, request.Token) : default, candidate)).ToArray();
                    return (selection with { ResolvedPair = pair }, results, selectedIndex);
                }, request.Token);
                if (request.IsCancellationRequested)
                    return;
                input = selection;
                Results.ItemsSource = loaded;
                Results.Visibility = loaded.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
                Results.SelectedIndex = selectedIndex;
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

    private string StatusText(PickerResult item) => ExplorerLayout ? "" : item.Report.Field("status").Text() == "failed"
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

        var showStart = ExplorerLayout && selected is null;
        DropHeading.Visibility = showStart ? Visibility.Visible : Visibility.Collapsed;
        PickerLabel.Visibility = ExplorerLayout ? Visibility.Collapsed : Visibility.Visible;
        FilesButton.Content = ExplorerLayout ? "Open model" : "Open files…";
        FolderButton.Content = ExplorerLayout ? "Open folder" : "Open folder…";
        FilesButton.Visibility = FolderButton.Visibility = !ExplorerLayout || showStart ? Visibility.Visible : Visibility.Collapsed;
        PairButton.Visibility = ClearButton.Visibility = ExplorerLayout ? Visibility.Collapsed : Visibility.Visible;
        VerticalAlignment = showStart ? VerticalAlignment.Center : VerticalAlignment.Top;
        PickerActions.HorizontalAlignment = showStart ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        Status.TextAlignment = showStart ? TextAlignment.Center : TextAlignment.Left;
        PickerSurface.Padding = showStart ? new Thickness(16, 38, 16, 34) : ExplorerLayout ? new Thickness(0) : new Thickness(12);
        PickerSurface.Background = ExplorerLayout && !showStart ? System.Windows.Media.Brushes.Transparent :
            (System.Windows.Media.Brush)FindResource("SidebarBrush");
        PickerSurface.BorderThickness = ExplorerLayout && !showStart ? new Thickness(0) : new Thickness(1);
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
                var report = selected.Report;
                var withFingerprint = await Task.Run(() =>
                {
                    var fingerprint = NativeInspection.Fingerprint(path, request.Token);
                    var updated = JsonNode.Parse(report.GetRawText(), documentOptions: new() { MaxDepth = 256 })!.AsObject();
                    updated["fileHash"] = JsonSerializer.SerializeToNode(fingerprint);
                    return JsonSerializer.SerializeToElement(updated, MainWindow.ReportData);
                }, request.Token);
                if (request.IsCancellationRequested)
                    return;
                selected.Report = withFingerprint;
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

    private void ClearSelection(object sender, RoutedEventArgs args) => Reset();

    internal void FocusOpenModel() => FilesButton.Focus();

    internal void Reset()
    {
        Cancel();
        work = null;
        input = null;
        Results.ItemsSource = null;
        Results.Visibility = Visibility.Collapsed;
        ClearButton.IsEnabled = false;
        Status.Text = ExplorerLayout ? "" : "You can also drop files or a folder here.";
        UpdateActions();
    }
}
