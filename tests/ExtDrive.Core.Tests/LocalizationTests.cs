using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace ExtDrive.Core.Tests;

/// <summary>
/// Checks the resource files of the WPF project as plain XML, so the check runs on any OS
/// without referencing the Windows-only application.
/// </summary>
public sealed partial class LocalizationTests
{
    private static readonly string Folder = RepoFiles.Get("src", "ExtDrive.App", "Localization");

    [Fact]
    public void Every_language_has_the_same_keys()
    {
        var neutral = Load("Strings.resx");
        foreach (var file in TranslationFiles())
        {
            var translated = Load(Path.GetFileName(file));
            Assert.Empty(neutral.Keys.Except(translated.Keys));
            Assert.Empty(translated.Keys.Except(neutral.Keys));
        }
    }

    [Fact]
    public void Translations_keep_format_placeholders()
    {
        var neutral = Load("Strings.resx");
        foreach (var file in TranslationFiles())
        {
            foreach (var (key, text) in Load(Path.GetFileName(file)))
            {
                // A key missing from the neutral file is reported by Every_language_has_the_same_keys.
                if (!neutral.TryGetValue(key, out var original))
                {
                    continue;
                }

                Assert.True(
                    Placeholders(original).SetEquals(Placeholders(text)),
                    $"{Path.GetFileName(file)}: \"{key}\" uses other {{n}} placeholders than the neutral text.");
            }
        }
    }

    [Fact]
    public void No_value_is_empty()
    {
        foreach (var file in TranslationFiles().Append(Path.Combine(Folder, "Strings.resx")))
        {
            foreach (var (key, text) in Load(Path.GetFileName(file)))
            {
                Assert.False(string.IsNullOrWhiteSpace(text), $"{Path.GetFileName(file)}: \"{key}\" is empty.");
            }
        }
    }

    [Fact]
    public void Every_key_used_in_the_application_is_defined()
    {
        // Literal keys only: {loc:Tr Key} in XAML, Loc.Get("Key") / Loc.Format("Key", ...) and
        // LocalizedOption<T>(value, "Key") in C#. Keys built at runtime ($"Theme_{t}") are not seen.
        var defined = Load("Strings.resx").Keys.ToHashSet(StringComparer.Ordinal);
        var app = RepoFiles.Get("src", "ExtDrive.App");
        var missing = new List<string>();
        foreach (var file in Directory.EnumerateFiles(app, "*.*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(app, file);
            if (relative.StartsWith("obj", StringComparison.Ordinal) || relative.StartsWith("bin", StringComparison.Ordinal)
                || !(file.EndsWith(".xaml", StringComparison.Ordinal) || file.EndsWith(".cs", StringComparison.Ordinal)))
            {
                continue;
            }

            // Comment lines may show syntax examples such as {loc:Tr Key}: skip them.
            var code = string.Join('\n', File.ReadLines(file).Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));
            foreach (Match m in UsedKey().Matches(code))
            {
                var key = m.Groups["key"].Value;
                if (!defined.Contains(key))
                {
                    missing.Add($"{relative}: {key}");
                }
            }
        }

        Assert.Empty(missing);
    }

    private static IEnumerable<string> TranslationFiles() =>
        Directory.GetFiles(Folder, "Strings.*.resx").OrderBy(f => f, StringComparer.Ordinal);

    private static Dictionary<string, string> Load(string name) =>
        XDocument.Load(Path.Combine(Folder, name)).Root!
            .Elements("data")
            .ToDictionary(d => (string)d.Attribute("name")!, d => (string?)d.Element("value") ?? string.Empty, StringComparer.Ordinal);

    private static HashSet<string> Placeholders(string text) =>
        Placeholder().Matches(text).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);

    [GeneratedRegex(@"\{loc:Tr (?<key>\w+)\}|Loc\.(?:Get|Format)\(""(?<key>\w+)""|LocalizedOption<[\w.]+>\([^,()]+, ""(?<key>\w+)""\)")]
    private static partial Regex UsedKey();

    [GeneratedRegex(@"\{(\d+)(?:[,:][^}]*)?\}")]
    private static partial Regex Placeholder();
}
