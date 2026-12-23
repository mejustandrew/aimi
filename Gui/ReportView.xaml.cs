using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Inspector.Engine;

namespace Inspector.Gui;

public partial class ReportView : UserControl
{
    private sealed record Document(JsonElement Data, string? Name, string? Path, string? Command);

    private Document current = new(default, null, null, null);
    private readonly Stack<Document> parents = new();
    private IReadOnlyList<ReportRow> sectionRows = [];
    private Expander? activeSection;
    private int sectionVersion;

    public event RoutedEventHandler? CloseRequested;

    public ReportView()
    {
        InitializeComponent();
        SectionStorage.Content = null;
    }

    public void ShowDocument(JsonElement document, string? name = null, string? path = null, string? command = null)
    {
        parents.Clear();
        Display(new(document, name, path, command));
    }

    internal void PreserveScrollPosition()
    {
        if (!IsVisible)
            return;
        var document = current;
        var offset = ReportPanel.VerticalOffset;
        Dispatcher.InvokeAsync(() =>
        {
            if (ReferenceEquals(current, document))
                ReportPanel.ScrollToVerticalOffset(offset);
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void Display(Document displayed)
    {
        current = displayed;
        sectionVersion++;
        var document = displayed.Data;
        var hasDocument = document.ValueKind == JsonValueKind.Object;
        EmptyState.Visibility = hasDocument ? Visibility.Collapsed : Visibility.Visible;
        ReportPanel.Visibility = hasDocument ? Visibility.Visible : Visibility.Collapsed;
        CloseButton.Visibility = CloseRequested is null ? Visibility.Collapsed : Visibility.Visible;
        BackButton.Visibility = parents.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        var format = document.Field("format").Text();
        var header = document.Field("header");
        var formatLabel = format.Length == 0 ? "Folder" : DisplayFormat(format);
        if (format == "gguf" && header.Field("version").Text() is { Length: > 0 } version)
            formatLabel += " v" + version;
        var metadata = document.Field("metadata");
        var modelName = metadata.Field("general.name").Text();
        Heading.Text = modelName is { Length: > 0 and <= 200 } ? modelName :
            displayed.Name ?? (format.Length == 0 ? "Folder inventory" : formatLabel + " report");
        FormatBadge.Text = formatLabel;
        ModelPath.Text = displayed.Path ?? "";
        ModelPath.Visibility = displayed.Path is null ? Visibility.Collapsed : Visibility.Visible;
        var status = document.Field("status").Text();
        ReportStatus.Text = status switch
        {
            "failed" => "Inspection failed",
            "partial" => "Partially inspected",
            _ => displayed.Command is not null ? "Inspected locally" : "",
        };
        var hash = document.Field("fileHash").Field("value").Text();
        if (hash.Length > 0)
            ReportStatus.Text += Environment.NewLine + "SHA-256  " + hash;
        var revision = document.Field("revision").Text();
        if (revision.Length > 0)
            ReportStatus.Text = "Revision  " + revision;
        ReportStatus.Visibility = ReportStatus.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        CommandText.Text = displayed.Command ?? "";
        CommandPanel.Visibility = displayed.Command is null ? Visibility.Collapsed : Visibility.Visible;
        CopyButton.Content = "Copy CLI";

        var warnings = document.Field("warnings");
        var warningCount = warnings.ValueKind == JsonValueKind.Array ? warnings.GetArrayLength() : 0;
        WarningBanner.Visibility = warningCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        WarningSummary.Text = warningCount > 0
            ? $"{warningCount:N0} {(warningCount == 1 ? "warning" : "warnings")} · {warnings[0].Field("message").Text()}" : "";
        Metrics.ItemsSource = BuildMetrics(document).ToArray();
        MemoryButton.Visibility = document.Field("capabilities").Field("memory").ValueKind == JsonValueKind.True
            ? Visibility.Visible : Visibility.Collapsed;
        TraceButton.Visibility = document.Field("graph").Field("dependencyTrace").ValueKind == JsonValueKind.Object
            ? Visibility.Visible : Visibility.Collapsed;

        if (activeSection is not null)
            activeSection.Content = null;
        activeSection = null;
        sectionRows = [];
        Rows.ItemsSource = null;
        Sections.Children.Clear();
        Filter.Clear();
        ReportPanel.ScrollToTop();
        if (!hasDocument)
            return;

        Expander? first = null;
        foreach (var section in ReportPresentation.Sections(document))
        {
            var expander = new Expander
            {
                Header = section.Title,
                Tag = section,
                Background = (Brush)FindResource("SidebarBrush"),
                BorderBrush = (Brush)FindResource("DividerBrush"),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(5),
                Margin = new Thickness(0, 0, 0, 3),
            };
            expander.Expanded += ExpandSection;
            expander.Collapsed += CollapseSection;
            Sections.Children.Add(expander);
            if (first is null || (status == "failed" && section.Title == "Warnings"))
                first = expander;
        }
        if (first is not null)
            first.IsExpanded = true;
    }

    private static IEnumerable<KeyValuePair<string, string>> BuildMetrics(JsonElement report)
    {
        var header = report.Field("header");
        if (header.Field("fileSize") is { ValueKind: JsonValueKind.Number } fileSize &&
            fileSize.TryGetInt64(out var bytes) && bytes > 0)
            yield return new("File size", bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):N2} GiB" :
                bytes >= 1L << 20 ? $"{bytes / (double)(1L << 20):N2} MiB" : $"{bytes:N0} bytes");
        var tensors = report.Field("tensors");
        if (tensors.ValueKind == JsonValueKind.Array)
            yield return new("Tensors / arrays", $"{tensors.GetArrayLength():N0}");
        var nodes = report.Field("graph").Field("nodes");
        if (nodes.ValueKind == JsonValueKind.Array)
            yield return new("Graph nodes", $"{nodes.GetArrayLength():N0}");
        var files = report.Field("entries");
        if (files.ValueKind != JsonValueKind.Array)
            files = report.Field("files");
        if (files.ValueKind == JsonValueKind.Array)
            yield return new("Files", $"{files.GetArrayLength():N0}");
        var metadata = report.Field("metadata");
        if (metadata.Field("general.architecture").Text() is { Length: > 0 } architecture)
        {
            yield return new("Architecture", architecture);
            if (metadata.Field(architecture + ".context_length") is { ValueKind: JsonValueKind.Number } context &&
                context.TryGetInt64(out var length))
                yield return new("Context", $"{length:N0}");
        }
        else if (report.Field("metadataEntries") is { ValueKind: JsonValueKind.Array } entries)
        {
            yield return new("Metadata fields", $"{entries.GetArrayLength():N0}");
        }
    }

    private async void ExpandSection(object sender, RoutedEventArgs args)
    {
        if (sender is not Expander { Tag: ReportSection selected } expander || args.Source != expander)
            return;
        if (activeSection is not null)
            activeSection.IsExpanded = false;
        activeSection = expander;
        expander.Content = SectionContent;
        Filter.Clear();
        Count.Text = "Preparing rows…";
        var version = ++sectionVersion;
        var rows = await Task.Run(selected.Build);
        if (version != sectionVersion)
            return;
        sectionRows = rows;
        await ApplyFilterAsync();
    }

    private void CollapseSection(object sender, RoutedEventArgs args)
    {
        if (sender is not Expander expander || args.Source != expander || activeSection != expander)
            return;
        sectionVersion++;
        activeSection = null;
        expander.Content = null;
        sectionRows = [];
        Rows.ItemsSource = null;
    }

    private async void FilterRows(object sender, TextChangedEventArgs args) => await ApplyFilterAsync();

    private async Task ApplyFilterAsync()
    {
        if (Rows is null || activeSection is null)
            return;
        var version = sectionVersion;
        var source = sectionRows;
        var search = Filter.Text.Trim();
        var rows = search.Length == 0 ? source : await Task.Run(() => source.Where(row =>
            row.Name.Contains(search, StringComparison.OrdinalIgnoreCase) ||
            row.Summary.Contains(search, StringComparison.OrdinalIgnoreCase)).ToArray());
        if (version != sectionVersion || !ReferenceEquals(source, sectionRows) || search != Filter.Text.Trim())
            return;
        Rows.ItemsSource = rows;
        Count.Text = $"{rows.Count:N0} rows";
    }

    private void Close(object sender, RoutedEventArgs args) => CloseRequested?.Invoke(this, args);

    private void CopyCommand(object sender, RoutedEventArgs args)
    {
        if (current.Command is not { } command)
            return;
        try
        {
            Clipboard.SetText(command);
            CopyButton.Content = "Copied";
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            CopyButton.Content = "Retry copy";
        }
    }

    private void SelectRow(object sender, SelectionChangedEventArgs args)
    {
        var row = Rows.SelectedItem as ReportRow;
        Detail.Text = row?.Detail ?? "";
        OpenButton.IsEnabled = row?.Nested.ValueKind == JsonValueKind.Object;
    }

    private void OpenDetail(object sender, RoutedEventArgs args)
    {
        if (Rows.SelectedItem is ReportRow { Nested.ValueKind: JsonValueKind.Object } row)
        {
            parents.Push(current);
            Display(new(row.Nested, row.Name, null, null));
        }
    }

    private void Back(object sender, RoutedEventArgs args)
    {
        if (parents.TryPop(out var document))
            Display(document);
    }

    private async void Export(object sender, RoutedEventArgs args)
    {
        var format = current.Data.Field("format").Text();
        await MainWindow.SaveJsonAsync(current.Data, format.Length == 0 ? "folder-inventory.json" : format + "-report.json");
    }

    private void Estimate(object sender, RoutedEventArgs args)
    {
        var window = new Window
        {
            Owner = Window.GetWindow(this),
            Title = "Model memory estimate",
            Width = 660, Height = 580, MinWidth = 480, MinHeight = 350,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new ModelMemoryView(current.Data),
        };
        window.Show();
    }

    private void OpenTrace(object sender, RoutedEventArgs args)
    {
        var window = new Window
        {
            Owner = Window.GetWindow(this),
            Title = "ONNX dependency graph",
            Width = 1040, Height = 680, MinWidth = 540, MinHeight = 400,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new DependencyGraphView(current.Data.Field("graph").Field("dependencyTrace")),
        };
        window.Show();
    }

    internal static string DisplayFormat(string format) => format switch
    {
        "safetensors" => "SafeTensors",
        "openvino" => "OpenVINO IR",
        "tflite" => "TensorFlow Lite",
        "coreml" => "Core ML",
        "npy" => "NumPy NPY",
        "npz" => "NumPy NPZ",
        _ => format.ToUpperInvariant(),
    };
}
