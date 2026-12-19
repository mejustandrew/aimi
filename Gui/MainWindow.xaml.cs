using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace Inspector.Gui;

public partial class MainWindow : Window
{
    internal static readonly JsonSerializerOptions ReportJson = new() { WriteIndented = true, MaxDepth = 256 };
    internal static readonly JsonSerializerOptions ReportData = new() { MaxDepth = 256 };
    private IReadOnlyList<ComparisonRow> comparison = [];
    private CancellationTokenSource? comparisonWork;
    private CancellationTokenSource? sampleWork;
    private bool referenceLoaded;

    public MainWindow()
    {
        InitializeComponent();
        InspectPicker.SelectionChanged += (_, _) => InspectReport.ShowDocument(InspectPicker.SelectedReport);
        LeftPicker.SelectionChanged += ClearComparison;
        RightPicker.SelectionChanged += ClearComparison;
        ReferenceViewer.IsVisibleChanged += (_, _) =>
        {
            if (ReferenceViewer.IsVisible && !referenceLoaded)
            {
                ReferencePicker.ItemsSource = ReferenceContent.List();
                ReferencePicker.SelectedIndex = 0;
                referenceLoaded = true;
            }
        };
    }

    private async void CompareModels(object sender, RoutedEventArgs args)
    {
        var left = LeftPicker.SelectedReport;
        var right = RightPicker.SelectedReport;
        if (left.ValueKind == JsonValueKind.Undefined || right.ValueKind == JsonValueKind.Undefined)
        {
            CompareStatus.Text = "Select both models.";
            return;
        }

        ClearComparison(sender, args);
        using var request = new CancellationTokenSource();
        comparisonWork = request;
        CompareStatus.Text = "Comparing inspected fields…";
        try
        {
            var completed = await Task.Run(() => ReportComparison.Compare(left, right, request.Token), request.Token);
            if (request.IsCancellationRequested)
                return;
            comparison = completed;
            var changed = comparison.Count(row => row.Status != "Unchanged");
            CompareStatus.Text = $"{changed:N0} differences in {comparison.Count:N0} fields";
            ExportComparison.IsEnabled = true;
            FilterComparison(sender, args);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (InvalidOperationException error)
        {
            CompareStatus.Text = error.Message;
        }
        catch (ArgumentException error)
        {
            CompareStatus.Text = error.Message;
        }
        finally
        {
            if (comparisonWork == request)
                comparisonWork = null;
        }
    }

    private void ClearComparison(object? sender, EventArgs args)
    {
        comparisonWork?.Cancel();
        comparison = [];
        ComparisonGrid.ItemsSource = null;
        CompareStatus.Text = "";
        ExportComparison.IsEnabled = false;
    }

    private void FilterComparison(object sender, RoutedEventArgs args)
    {
        if (ComparisonGrid is null)
            return;
        var term = CompareFilter.Text.Trim();
        ComparisonGrid.ItemsSource = comparison.Where(row =>
            (ShowEqual.IsChecked == true || row.Status != "Unchanged") &&
            (term.Length == 0 || row.Name.Contains(term, StringComparison.OrdinalIgnoreCase) ||
             row.Left.Contains(term, StringComparison.OrdinalIgnoreCase) ||
             row.Right.Contains(term, StringComparison.OrdinalIgnoreCase))).ToArray();
    }

    private async void SaveComparison(object sender, RoutedEventArgs args) =>
        await SaveJsonAsync(comparison.Select(row => new { row.Name, row.Status, row.LeftValue, row.RightValue }), "model-comparison.json");

    private async void OpenSample(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: string id })
            return;
        sampleWork?.Cancel();
        using var request = new CancellationTokenSource();
        sampleWork = request;
        SampleStatus.Text = "Opening bundled report…";
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Samples", id + ".json");
            await using var stream = File.OpenRead(path);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: request.Token);
            if (request.IsCancellationRequested)
                return;
            SampleReport.ShowDocument(document.RootElement.Clone());
            SampleStatus.Text = "Bundled sample report";
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            if (!request.IsCancellationRequested)
                SampleStatus.Text = error.Message;
        }
        finally
        {
            if (sampleWork == request)
                sampleWork = null;
        }
    }

    private void SelectReference(object sender, SelectionChangedEventArgs args)
    {
        if (ReferencePicker.SelectedItem is ReferenceGuide guide)
            ReferenceViewer.Document = ReferenceContent.Load(guide);
    }

    internal static async Task SaveJsonAsync(object report, string name)
    {
        var dialog = new SaveFileDialog { Filter = "JSON reports (*.json)|*.json", FileName = name };
        if (dialog.ShowDialog() != true)
            return;
        var temporary = Path.Combine(Path.GetDirectoryName(dialog.FileName)!, $".inspector-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
                await JsonSerializer.SerializeAsync(stream, report, ReportJson);
            File.Move(temporary, dialog.FileName, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            MessageBox.Show(error.Message, "Could not save report", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    protected override void OnClosed(EventArgs args)
    {
        InspectPicker.Cancel();
        LeftPicker.Cancel();
        RightPicker.Cancel();
        comparisonWork?.Cancel();
        sampleWork?.Cancel();
        base.OnClosed(args);
    }
}
