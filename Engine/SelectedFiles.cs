using System.IO;

namespace Inspector.Engine;

public sealed record SelectedFile(string FullPath, string Path, string Name);

public static class SelectedFiles
{
    public static IReadOnlyList<SelectedFile> Expand(IEnumerable<string> inputs, CancellationToken cancellationToken = default)
    {
        var sources = inputs.Select(Path.GetFullPath).ToArray();
        if (sources.Length == 0)
            throw new ArgumentException("Select at least one path.");
        var files = new List<SelectedFile>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var commonDirectory = CommonDirectory(sources);

        foreach (var source in sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (HasGitSegment(source))
                continue;

            if (File.Exists(source))
                Add(source, commonDirectory ?? Path.GetDirectoryName(source)!);
            else if (Directory.Exists(source))
                foreach (var file in Enumerate(source, cancellationToken))
                    Add(file, commonDirectory ?? Directory.GetParent(source)?.FullName ?? source);
            else
                throw new FileNotFoundException($"Input does not exist: {source}");
        }

        if (files.Count == 0)
            throw new ArgumentException("The selected paths contain no files.");

        return files;

        void Add(string fullPath, string relativeTo)
        {
            var path = Path.GetRelativePath(relativeTo, fullPath).Replace('\\', '/');
            if (seen.Add(fullPath))
                files.Add(new SelectedFile(fullPath, path, Path.GetFileName(fullPath)));
        }
    }

    private static string? CommonDirectory(string[] sources)
    {
        var common = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(sources[0]));
        while (common is not null && sources.Any(source => !IsWithin(common, source)))
            common = Path.GetDirectoryName(common);
        return common;
    }

    private static bool IsWithin(string directory, string path)
    {
        var relative = Path.GetRelativePath(directory, path);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal);
    }

    private static bool HasGitSegment(string path) =>
        path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Contains(".git", StringComparer.OrdinalIgnoreCase);

    private static IEnumerable<string> Enumerate(string directory, CancellationToken cancellationToken)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory).Order(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Path.GetFileName(entry).Equals(".git", StringComparison.OrdinalIgnoreCase))
                continue;

            var attributes = File.GetAttributes(entry);
            if (attributes.HasFlag(FileAttributes.ReparsePoint))
                continue;

            if (attributes.HasFlag(FileAttributes.Directory))
            {
                foreach (var file in Enumerate(entry, cancellationToken))
                    yield return file;
            }
            else
                yield return entry;
        }
    }
}
