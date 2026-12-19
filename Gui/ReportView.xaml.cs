using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Inspector.Engine;

namespace Inspector.Gui;

public partial class ReportView : UserControl
{
    private JsonElement current;
    private readonly Stack<JsonElement> parents = new();
    private IReadOnlyList<ReportRow> sectionRows = [];
    private int sectionVersion;

    public ReportView() => InitializeComponent();

    public void ShowDocument(JsonElement document)
    {
        parents.Clear();
        Display(document, nested: false);
    }

    private void Display(JsonElement document, bool nested)
    {
        current = document;
        sectionVersion++;
        var hasDocument = document.ValueKind == JsonValueKind.Object;
        EmptyState.Visibility = hasDocument ? Visibility.Collapsed : Visibility.Visible;
        ReportPanel.Visibility = hasDocument ? Visibility.Visible : Visibility.Collapsed;
        BackButton.Visibility = nested ? Visibility.Visible : Visibility.Collapsed;
        var format = document.Field("format").Text();
        Heading.Text = format.Length > 0 ? DisplayFormat(format) : document.Field("revision").Text().Length > 0
            ? "Sample folder" : "Folder inventory";
        ReportStatus.Text = string.Join("  •  ", new[] { document.Field("status").Text(),
            document.Field("fileHash").Field("value").Text(), document.Field("revision").Text() }
            .Where(item => item.Length > 0));
        MemoryButton.Visibility = document.Field("capabilities").Field("memory").ValueKind == JsonValueKind.True
            ? Visibility.Visible : Visibility.Collapsed;
        TraceButton.Visibility = document.Field("graph").Field("dependencyTrace").ValueKind == JsonValueKind.Object
            ? Visibility.Visible : Visibility.Collapsed;
        sectionRows = [];
        Rows.ItemsSource = null;
        Sections.ItemsSource = hasDocument ? ReportPresentation.Sections(document) : null;
        Sections.SelectedIndex = hasDocument ? 0 : -1;
        Filter.Clear();
    }

    private async void SelectSection(object sender, SelectionChangedEventArgs args)
    {
        var version = ++sectionVersion;
        sectionRows = [];
        Rows.ItemsSource = null;
        if (Sections.SelectedItem is not ReportSection selected)
            return;
        Count.Text = "Preparing rows…";
        var rows = await Task.Run(selected.Build);
        if (version != sectionVersion)
            return;
        sectionRows = rows;
        FilterRows(sender, args);
    }

    private void FilterRows(object sender, TextChangedEventArgs args) => ApplyFilter();

    private void FilterRows(object sender, SelectionChangedEventArgs args) => ApplyFilter();

    private void ApplyFilter()
    {
        if (Rows is null || Count is null)
            return;
        var search = Filter.Text.Trim();
        var rows = search.Length == 0 ? sectionRows : sectionRows.Where(row =>
            row.Name.Contains(search, StringComparison.OrdinalIgnoreCase) ||
            row.Summary.Contains(search, StringComparison.OrdinalIgnoreCase)).ToArray();
        Rows.ItemsSource = rows;
        Count.Text = $"{rows.Count:N0} rows";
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
            Display(row.Nested, nested: true);
        }
    }

    private void Back(object sender, RoutedEventArgs args)
    {
        if (parents.TryPop(out var document))
            Display(document, nested: parents.Count > 0);
    }

    private async void Export(object sender, RoutedEventArgs args)
    {
        var format = current.Field("format").Text();
        await MainWindow.SaveJsonAsync(current, format.Length == 0 ? "folder-inventory.json" : format + "-report.json");
    }

    private void Estimate(object sender, RoutedEventArgs args)
    {
        var window = new Window
        {
            Owner = Window.GetWindow(this),
            Title = "Model memory estimate",
            Width = 660, Height = 580, MinWidth = 480, MinHeight = 350,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new ModelMemoryView(current),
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
            Content = new DependencyGraphView(current.Field("graph").Field("dependencyTrace")),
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
