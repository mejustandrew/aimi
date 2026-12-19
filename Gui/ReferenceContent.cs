using System.IO;
using System.Net;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Documents;

namespace Inspector.Gui;

internal sealed record ReferenceGuide(string Title, string Path);

internal static partial class ReferenceContent
{
    internal static IReadOnlyList<ReferenceGuide> List()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "Reference");
        if (!Directory.Exists(directory))
            return [];
        return Directory.EnumerateFiles(directory, "*.html").Select(path =>
        {
            var title = TitleTag().Match(File.ReadAllText(path)).Groups[1].Value;
            return new ReferenceGuide(WebUtility.HtmlDecode(title).Trim(), path);
        }).OrderBy(guide => Path.GetFileName(guide.Path) != "index.html")
            .ThenBy(guide => guide.Title, StringComparer.CurrentCulture).ToArray();
    }

    internal static FlowDocument Load(ReferenceGuide guide)
    {
        var document = new FlowDocument { PagePadding = new Thickness(12), ColumnWidth = double.PositiveInfinity };
        try
        {
            // The input is the shipped reference text. The desktop app renders it as native WPF text.
            var source = File.ReadAllText(guide.Path);
            var main = MainContent().Match(source).Groups[1].Value;
            var article = ArticleContent().Match(main);
            var content = article.Success ? article.Groups[1].Value : main;
            foreach (Match block in Blocks().Matches(content))
            {
                var tag = block.Groups["tag"].Value.ToLowerInvariant();
                var raw = Tag().Replace(block.Groups["text"].Value, " ");
                var text = Spaces().Replace(WebUtility.HtmlDecode(raw), " ").Trim();
                if (text.Length == 0)
                    continue;
                var paragraph = new Paragraph(new Run(tag == "li" ? "•  " + text : text));
                if (tag.StartsWith('h'))
                {
                    paragraph.FontSize = tag == "h1" ? 22 : 17;
                    paragraph.FontWeight = FontWeights.SemiBold;
                    paragraph.KeepWithNext = true;
                }
                document.Blocks.Add(paragraph);
            }
            if (document.Blocks.Count == 0)
                document.Blocks.Add(new Paragraph(new Run(guide.Title)));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            document.Blocks.Add(new Paragraph(new Run(error.Message)));
        }
        return document;
    }

    [GeneratedRegex(@"<title>(.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex TitleTag();

    [GeneratedRegex(@"<main\b[^>]*>(.*?)</main>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex MainContent();

    [GeneratedRegex(@"<article\b[^>]*>(.*?)</article>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ArticleContent();

    [GeneratedRegex(@"<(?<tag>h[1-4]|p|li|pre|tr)\b[^>]*>(?<text>.*?)</\k<tag>>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Blocks();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex Tag();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
