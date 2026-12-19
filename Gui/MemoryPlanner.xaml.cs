using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Inspector.Engine;

namespace Inspector.Gui;

public partial class MemoryPlanner : UserControl
{
    private static readonly Quantization Custom = new("Custom effective bits", 0, 0);

    public MemoryPlanner()
    {
        InitializeComponent();
        QuantizationPicker.ItemsSource = MemoryEstimator.Profiles.Append(Custom).ToArray();
        QuantizationPicker.SelectedItem = Custom;
    }

    private void QuantizationChanged(object sender, SelectionChangedEventArgs args)
    {
        if (Bits is not null)
            Bits.IsEnabled = QuantizationPicker.SelectedItem as Quantization == Custom;
    }

    private void Calculate(object sender, RoutedEventArgs args)
    {
        try
        {
            var parameters = ParseDecimal(Parameters.Text, "Stored parameters") * 1e9;
            if (Math.Abs(parameters - Math.Round(parameters)) < 0.001)
                parameters = Math.Round(parameters);
            var profile = QuantizationPicker.SelectedItem as Quantization ?? Custom;
            if (profile == Custom)
            {
                var bits = ParseDecimal(Bits.Text, "Effective bits per weight");
                profile = new Quantization(Custom.Name, bits, bits);
            }
            var (low, high) = MemoryEstimator.Manual(parameters, profile, ParseInteger(Layers.Text, "Attention layers"),
                ParseInteger(Heads.Text, "KV heads"), ParseInteger(KeySize.Text, "Key dimension"),
                ParseInteger(ValueSize.Text, "Value dimension"), ParseInteger(Context.Text, "Cached tokens"),
                ParseInteger(Sequences.Text, "Parallel sequences"), Precision.SelectedIndex == 0 ? 2 : 4);
            var total = Range(low.Total, high.Total);
            Result.Text = $"Weights   {Range(low.Weights, high.Weights)}\nKV cache   {Range(low.Cache, high.Cache)}\n" +
                $"Runtime overhead   {Range(low.Overhead, high.Overhead)}\n" +
                $"Estimated RAM (CPU only)   {total}\nEstimated VRAM (full GPU offload)   {total}\n\n" +
                $"Planning estimate based on {profile.MinimumBits:G}–{profile.MaximumBits:G} effective bits per weight.";
        }
        catch (ArgumentException error)
        {
            Result.Text = error.Message;
        }
    }

    private static double ParseDecimal(string text, string name) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out var value) && double.IsFinite(value) && value > 0
            ? value : throw new ArgumentException($"{name} must be a positive number.");

    private static long ParseInteger(string text, string name) =>
        long.TryParse(text, NumberStyles.Integer, CultureInfo.CurrentCulture, out var value) && value > 0
            ? value : throw new ArgumentException($"{name} must be a positive integer.");

    internal static string Range(double low, double high)
    {
        var minimum = (low / (1L << 30)).ToString("N2");
        var maximum = (high / (1L << 30)).ToString("N2");
        return minimum == maximum ? $"{minimum} GiB" : $"{minimum}–{maximum} GiB";
    }
}
