using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Inspector.Engine;

namespace Inspector.Gui;

internal sealed class DependencyGraphView : DockPanel
{
    private const int PageSize = 400;
    private const double WidthPerColumn = 220;
    private const double HeightPerRow = 64;
    private const double NodeWidth = 178;
    private readonly JsonElement trace;
    private readonly ComboBox direction = new() { MinWidth = 112 };
    private readonly TextBlock status = new() { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
    private readonly TextBox details = new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, Height = 115,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontFamily = new FontFamily("Consolas") };
    private readonly Canvas canvas = new() { Background = Brushes.WhiteSmoke };
    private readonly Button previous = new() { Content = "Previous", Padding = new Thickness(8, 4, 8, 4) };
    private readonly Button next = new() { Content = "Next", Padding = new Thickness(8, 4, 8, 4) };
    private GraphItem[] items = [];
    private JsonElement graph;
    private int page;

    private sealed record GraphItem(string Key, string Label, string Type, int Depth, JsonElement Data);

    public DependencyGraphView(JsonElement trace)
    {
        this.trace = trace;
        Margin = new Thickness(12);
        var toolbar = new WrapPanel { Margin = new Thickness(0, 0, 0, 7) };
        direction.ItemsSource = new[] { "Forward", "Backward" };
        direction.SelectionChanged += (_, _) => Load();
        previous.Click += (_, _) => { page--; Draw(); };
        next.Click += (_, _) => { page++; Draw(); };
        foreach (var control in new UIElement[]
                 { new Label { Content = "Trace direction", Target = direction }, direction, previous, next, status })
            toolbar.Children.Add(control);
        SetDock(toolbar, Dock.Top);
        SetDock(details, Dock.Bottom);
        Children.Add(toolbar);
        Children.Add(details);
        Children.Add(new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = canvas,
        });
        direction.SelectedIndex = 0;
    }

    private void Load()
    {
        var mode = direction.SelectedIndex == 1 ? "backward" : "forward";
        graph = trace.Field(mode);
        var tensors = trace.Field("tensors").Items().ToDictionary(item => item.Field("name").Text(), StringComparer.Ordinal);
        var nodes = trace.Field("nodes").Items().ToDictionary(item => item.Field("id").Text(), StringComparer.Ordinal);
        items = graph.Field("tensorNames").Items().Select(tensor =>
            Create("tensor", tensor.Text(), "tensorDepths", tensors, default))
            .Concat(graph.Field("nodeIds").Items().Select(node =>
                Create("node", node.Text(), "nodeDepths", nodes, "label")))
            .OrderBy(item => item.Depth).ThenBy(item => item.Label, StringComparer.CurrentCulture).ToArray();
        page = 0;
        Draw();

        GraphItem Create(string kind, string id, string depthField, IReadOnlyDictionary<string, JsonElement> descriptors,
            string? labelField)
        {
            var data = descriptors.GetValueOrDefault(id);
            var label = labelField is null ? id : data.Field(labelField).Text();
            var depth = graph.Field(depthField).Field(id);
            return new GraphItem(kind + ":" + id, label.Length == 0 ? kind + " " + id : label, kind,
                depth.ValueKind == JsonValueKind.Number && depth.TryGetInt32(out var value) ? value : 0, data);
        }
    }

    private void Draw()
    {
        canvas.Children.Clear();
        details.Clear();
        var shown = items.Skip(page * PageSize).Take(PageSize).ToArray();
        previous.IsEnabled = page > 0;
        next.IsEnabled = (page + 1) * PageSize < items.Length;
        var edgeCount = graph.Field("edges").ValueKind == JsonValueKind.Array ? graph.Field("edges").GetArrayLength() : 0;
        status.Text = shown.Length > 0
            ? $"  {page * PageSize + 1:N0}–{page * PageSize + shown.Length:N0} of {items.Length:N0} items  ·  {edgeCount:N0} total links"
            : "  The selected direction has no reachable graph items.";

        var locations = new Dictionary<string, Point>(StringComparer.Ordinal);
        var columns = shown.GroupBy(item => item.Depth).ToArray();
        canvas.Width = Math.Max(330, columns.Length * WidthPerColumn + 28);
        canvas.Height = Math.Max(220, columns.Select(column => column.Count()).DefaultIfEmpty().Max() * HeightPerRow + 24);
        for (var column = 0; column < columns.Length; column++)
        {
            var row = 0;
            foreach (var item in columns[column])
                locations.Add(item.Key, new Point(14 + column * WidthPerColumn, 12 + row++ * HeightPerRow));
        }

        // Draw visible edges as one geometry to keep the visual tree small.
        var connections = new StreamGeometry();
        using (var context = connections.Open())
        {
            foreach (var edge in graph.Field("edges").Items())
            {
                if (!locations.TryGetValue(edge.Field("fromType").Text() + ":" + edge.Field("from").Text(), out var from) ||
                    !locations.TryGetValue(edge.Field("toType").Text() + ":" + edge.Field("to").Text(), out var to))
                    continue;
                var start = new Point(from.X + NodeWidth, from.Y + 22);
                var end = new Point(to.X, to.Y + 22);
                var midpoint = (start.X + end.X) / 2;
                context.BeginFigure(start, false, false);
                context.BezierTo(new Point(midpoint, start.Y), new Point(midpoint, end.Y), end, true, false);
                context.BeginFigure(new Point(end.X - 7, end.Y - 4), false, false);
                context.LineTo(end, true, false);
                context.LineTo(new Point(end.X - 7, end.Y + 4), true, false);
            }
        }
        connections.Freeze();
        canvas.Children.Add(new Path { Data = connections, Stroke = Brushes.SlateGray, StrokeThickness = 1.15,
            IsHitTestVisible = false });

        foreach (var item in shown)
        {
            var location = locations[item.Key];
            var label = new TextBlock { Text = item.Label, TextTrimming = TextTrimming.CharacterEllipsis };
            var button = new Button
            {
                Content = label, Height = 44, Width = NodeWidth, Padding = new Thickness(8, 0, 8, 0),
                ToolTip = item.Label, Background = item.Type == "node" ? Brushes.LightSteelBlue : Brushes.White,
                HorizontalContentAlignment = HorizontalAlignment.Left,
            };
            System.Windows.Automation.AutomationProperties.SetName(button, item.Type + " " + item.Label);
            button.Click += (_, _) => details.Text = item.Data.ValueKind == JsonValueKind.Object
                ? JsonSerializer.Serialize(item.Data, MainWindow.ReportJson) : item.Label;
            Canvas.SetLeft(button, location.X);
            Canvas.SetTop(button, location.Y);
            canvas.Children.Add(button);
        }
    }
}
