using System.Text.RegularExpressions;

namespace VoiceKeep.Infrastructure;

public static partial class IncompleteRecordings
{
    public static IReadOnlyList<string> Find(string folder) => Directory.Exists(folder)
        ? Directory.EnumerateFiles(folder, "*.opus.partial").Where(path => FileName().IsMatch(Path.GetFileName(path))).ToArray()
        : Array.Empty<string>();

    [GeneratedRegex(@"^\d{8}_\d{6}(?:_\d+)?\.opus\.partial$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FileName();
}
