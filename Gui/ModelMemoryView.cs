using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Inspector.Engine;

namespace Inspector.Gui;

internal sealed class ModelMemoryView : DockPanel
{
    private readonly JsonElement report;
    private readonly ComboBox contexts = new() { MinWidth = 100, IsEditable = true };
    private readonly TextBox sequences = new() { Text = "1", MinWidth = 55 };
    private readonly TextBlock summary = new() { Margin = new Thickness(0, 12, 0, 12), TextWrapping = TextWrapping.Wrap };
    private readonly DataGrid projections = new() { IsReadOnly = true, CanUserAddRows = false, AutoGenerateColumns = false };

    public ModelMemoryView(JsonElement report)
    {
        this.report = report;
        Margin = new Thickness(14);
        var toolbar = new WrapPanel();
        var contextLabel = new Label { Content = "Context tokens", Target = contexts };
        var sequencesLabel = new Label { Content = "Parallel sequences", Target = sequences };
        var update = new Button { Content = "Calculate", Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(8, 0, 0, 0) };
        update.Click += (_, _) => Estimate();
        foreach (var control in new UIElement[] { contextLabel, contexts, sequencesLabel, sequences, update })
            toolbar.Children.Add(control);
        var options = MemoryEstimator.Contexts(report);
        contexts.ItemsSource = options.Choices;
        contexts.SelectedItem = options.Default;
        SetDock(toolbar, Dock.Top);
        SetDock(summary, Dock.Top);
        Children.Add(toolbar);
        Children.Add(summary);
        if (report.Field("format").Text() == "gguf")
        {
            projections.Columns.Add(Column("Quantization", nameof(ProjectionRow.Name)));
            projections.Columns.Add(Column("File size", nameof(ProjectionRow.FileSize)));
            projections.Columns.Add(Column("Estimated total", nameof(ProjectionRow.Total)));
            projections.Columns.Add(Column("Current mix", nameof(ProjectionRow.Closest)));
            Children.Add(projections);
        }
        Estimate();
    }

    private void Estimate()
    {
        if (!int.TryParse(contexts.Text, out var context) || context <= 0 ||
            !int.TryParse(sequences.Text, out var parallel) || parallel <= 0)
        {
            summary.Text = "Context and parallel sequences must be positive integers.";
            projections.ItemsSource = null;
            return;
        }

        var estimate = MemoryEstimator.FromReport(report, context, parallel);
        summary.Text = $"Weights   {MemoryPlanner.Range(estimate.Weights, estimate.Weights)}\n" +
            $"KV cache   {MemoryPlanner.Range(estimate.Cache, estimate.Cache)}\n" +
            $"Runtime overhead   {MemoryPlanner.Range(estimate.Overhead, estimate.Overhead)}\n" +
            $"Estimated total   {MemoryPlanner.Range(estimate.Total, estimate.Total)}  ·  Confidence: {estimate.Confidence}\n\n" +
            string.Join("\n", estimate.Notes) + "\nRuntime allowance is 10% of weights or at least 256 MiB.";
        if (report.Field("format").Text() == "gguf")
            projections.ItemsSource = MemoryEstimator.ProjectGguf(report, estimate).Select(row =>
                new ProjectionRow(row.Profile.Name, MemoryPlanner.Range(row.MinimumFileBytes, row.MaximumFileBytes),
                    MemoryPlanner.Range(row.MinimumTotalBytes, row.MaximumTotalBytes), row.Closest ? "Closest" : "")).ToArray();
    }

    private static DataGridTextColumn Column(string header, string binding) =>
        new() { Header = header, Binding = new System.Windows.Data.Binding(binding), Width = new(1, DataGridLengthUnitType.Star) };

    private sealed record ProjectionRow(string Name, string FileSize, string Total, string Closest);
}
