using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EasyCopier.Tests.Shared;

public sealed partial class ArchitectureGuardrailTests
{
    private static readonly string[] SiblingSlices =
    [
        "History",
        "Library",
        "OsImageLauncher",
        "Settings",
        "SmartAdder",
        "TransferQueue"
    ];

    private static readonly HashSet<string> BuiltInWinUiResources = new(StringComparer.Ordinal)
    {
        "AccentButtonStyle",
        "BodyTextBlockStyle",
        "DefaultButtonStyle",
        "DefaultGridViewItemStyle",
        "SubtleButtonStyle",
        "BodyStrongTextBlockStyle",
        "CaptionTextBlockStyle",
        "SubtitleTextBlockStyle",
        "TitleTextBlockStyle"
    };

    [GeneratedRegex(@"^\s*using\s+(?:global::)?(EasyCopier\.[^;\s=]+)\s*;")]
    private static partial Regex UsingDirectiveRegex();

    [GeneratedRegex(@"x:Key\s*=\s*""([^""]+)""")]
    private static partial Regex XamlKeyDefinitionRegex();

    [GeneratedRegex(@"\{StaticResource\s+([^},\s]+)\s*\}")]
    private static partial Regex StaticResourceUsageRegex();

    [Fact]
    public void VerticalSlices_HaveZeroForbiddenCrossSliceImports()
    {
        string repoRoot = FindRepoRoot();
        string appRoot = Path.Combine(repoRoot, "Easy-Copier-v2");
        string[] csFiles = Directory.GetFiles(appRoot, "*.cs", SearchOption.AllDirectories)
            .Where(path => !IsBuildOutputPath(path))
            .ToArray();

        Assert.NotEmpty(csFiles);

        List<string> violations = [];

        foreach (string file in csFiles)
        {
            string relative = Path.GetRelativePath(appRoot, file).Replace('\\', '/');
            string[] lines = File.ReadAllLines(file);

            foreach (string line in lines)
            {
                Match match = UsingDirectiveRegex().Match(line);
                if (!match.Success)
                {
                    continue;
                }

                string importedNamespace = match.Groups[1].Value;

                if (relative.StartsWith("Shared/", StringComparison.OrdinalIgnoreCase))
                {
                    if (importedNamespace.StartsWith("EasyCopier.Features.", StringComparison.Ordinal))
                    {
                        violations.Add($"{relative} -> forbidden Shared import: {importedNamespace}");
                    }

                    continue;
                }

                if (relative.StartsWith("Features/Shell/Contracts/", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (string slice in SiblingSlices)
                    {
                        if (importedNamespace.StartsWith($"EasyCopier.Features.{slice}", StringComparison.Ordinal))
                        {
                            violations.Add($"{relative} -> forbidden Shell.Contracts import: {importedNamespace}");
                        }
                    }

                    continue;
                }

                foreach (string currentSlice in SiblingSlices)
                {
                    if (!relative.StartsWith($"Features/{currentSlice}/", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (!importedNamespace.StartsWith("EasyCopier.Features.", StringComparison.Ordinal))
                    {
                        break;
                    }

                    bool isOwnSlice = importedNamespace.Equals($"EasyCopier.Features.{currentSlice}", StringComparison.Ordinal)
                        || importedNamespace.StartsWith($"EasyCopier.Features.{currentSlice}.", StringComparison.Ordinal);
                    bool isShellContracts = importedNamespace.Equals("EasyCopier.Features.Shell.Contracts", StringComparison.Ordinal)
                        || importedNamespace.StartsWith("EasyCopier.Features.Shell.Contracts.", StringComparison.Ordinal);

                    if (!isOwnSlice && !isShellContracts)
                    {
                        violations.Add($"{relative} -> forbidden cross-slice import: {importedNamespace}");
                    }

                    break;
                }
            }
        }

        Assert.Empty(violations);
    }

    [Fact]
    public void CompositionRoot_ValidatesServiceGraphOnBuildAndScopes()
    {
        ServiceCollection services = CompositionRoot.CreateServiceCollection();
        using ServiceProvider provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true
        });

        Assert.NotNull(provider);
    }

    [Fact]
    public void XamlFiles_AllStaticResourceKeysResolveToRepoOrBuiltInWinUiKeys()
    {
        string repoRoot = FindRepoRoot();
        string appRoot = Path.Combine(repoRoot, "Easy-Copier-v2");
        string[] xamlFiles = Directory.GetFiles(appRoot, "*.xaml", SearchOption.AllDirectories)
            .Where(path => !IsBuildOutputPath(path))
            .ToArray();

        Assert.NotEmpty(xamlFiles);

        HashSet<string> definedKeys = new(StringComparer.Ordinal);
        List<string> contents = new(xamlFiles.Length);

        foreach (string file in xamlFiles)
        {
            string content = File.ReadAllText(file);
            contents.Add(content);

            foreach (Match match in XamlKeyDefinitionRegex().Matches(content))
            {
                _ = definedKeys.Add(match.Groups[1].Value);
            }
        }

        List<string> missingKeys = [];
        for (int i = 0; i < xamlFiles.Length; i++)
        {
            string relative = Path.GetRelativePath(appRoot, xamlFiles[i]).Replace('\\', '/');
            foreach (Match match in StaticResourceUsageRegex().Matches(contents[i]))
            {
                string key = match.Groups[1].Value;
                if (!definedKeys.Contains(key) && !BuiltInWinUiResources.Contains(key))
                {
                    missingKeys.Add($"{relative}: {{StaticResource {key}}}");
                }
            }
        }

        Assert.Empty(missingKeys);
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

