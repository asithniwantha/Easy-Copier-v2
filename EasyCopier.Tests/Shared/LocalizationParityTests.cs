using System.Text.RegularExpressions;
using System.Xml.Linq;
using EasyCopier.Shared.Platform;
using Xunit;

namespace EasyCopier.Tests.Shared;

public sealed partial class LocalizationParityTests
{
    [GeneratedRegex(@"x:Uid\s*=\s*""([^""]+)""")]
    private static partial Regex XUidRegex();

    [Fact]
    public void ResourcesResw_MatchesEveryXamlUidWithoutDuplicatesOrOrphans()
    {
        string repoRoot = FindRepoRoot();
        string appRoot = Path.Combine(repoRoot, "Easy-Copier-v2");
        string reswPath = Path.Combine(appRoot, "Strings", "en-US", "Resources.resw");

        Assert.True(File.Exists(reswPath), $"Missing localization resource file: {reswPath}");

        XDocument doc = XDocument.Load(reswPath);
        List<string> allEntryNames = doc.Root?
            .Elements("data")
            .Select(e => e.Attribute("name")?.Value ?? string.Empty)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .ToList() ?? [];

        List<string> duplicateEntryNames = allEntryNames
            .GroupBy(name => name, StringComparer.Ordinal)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToList();

        Assert.Empty(duplicateEntryNames);

        HashSet<string> reswBaseUids = new(
            allEntryNames.Select(n => n.Split('.')[0]),
            StringComparer.Ordinal);

        string[] xamlFiles = Directory.GetFiles(appRoot, "*.xaml", SearchOption.AllDirectories)
            .Where(path => !IsBuildOutputPath(path))
            .ToArray();

        Assert.NotEmpty(xamlFiles);

        HashSet<string> usedXamlUids = new(StringComparer.Ordinal);
        List<string> missingInResw = [];

        foreach (string xamlFile in xamlFiles)
        {
            string content = File.ReadAllText(xamlFile);
            foreach (Match match in XUidRegex().Matches(content))
            {
                string uid = match.Groups[1].Value;
                _ = usedXamlUids.Add(uid);
                if (!reswBaseUids.Contains(uid))
                {
                    missingInResw.Add($"{Path.GetFileName(xamlFile)}: x:Uid=\"{uid}\"");
                }
            }
        }

        Assert.Empty(missingInResw);

        List<string> orphanedDotEntries = allEntryNames
            .Where(name => name.Contains('.', StringComparison.Ordinal))
            .Where(name => !usedXamlUids.Contains(name.Split('.')[0]))
            .ToList();

        Assert.Empty(orphanedDotEntries);
    }

    [Fact]
    public void LocalizationService_FallsBackSafelyWhenMissingOrHeadless()
    {
        LocalizationService service = new();

        Assert.Equal("Library", service.GetString("MainLibraryTitle.Text", "Library"));
        Assert.Equal("Fallback Label", service.GetString("NonExistent.Key", "Fallback Label"));
        Assert.Equal("Copied 3 item(s)", service.Format("NonExistent.Format", "Copied {0} item(s)", 3));
        Assert.Equal(string.Empty, service.GetString(string.Empty, string.Empty));
    }

    private static bool IsBuildOutputPath(string fullPath)
    {
        string normalized = fullPath.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        string binSegment = $"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}";
        string objSegment = $"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}";
        return normalized.Contains(binSegment, StringComparison.OrdinalIgnoreCase)
            || normalized.Contains(objSegment, StringComparison.OrdinalIgnoreCase);
    }

    private static string FindRepoRoot()
    {
        DirectoryInfo? current = new(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "Easy-Copier-v2.slnx")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root containing Easy-Copier-v2.slnx.");
    }
}

