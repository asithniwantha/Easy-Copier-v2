using System.Security;
using System.Text.Json;
using EasyCopier.Features.Library.Scanning;
using EasyCopier.Features.Shell.Contracts;
using EasyCopier.Shared.Configuration;
using Microsoft.Extensions.Logging;

namespace EasyCopier.Features.Library.Metadata;

/// <summary>
/// Partial class implementation of <see cref="GameInfoDownloadService"/> handling game category downloading and mapping.
/// </summary>
public sealed partial class GameInfoDownloadService
{
    private static readonly Dictionary<string, GameCategory> KeywordCategoryMapping = new(StringComparer.OrdinalIgnoreCase)
    {
        { "shoot", GameCategory.Shooter },
        { "fps", GameCategory.Shooter },
        { "gun", GameCategory.Shooter },
        { "race", GameCategory.Racing },
        { "racing", GameCategory.Racing },
        { "car", GameCategory.Racing },
        { "driving", GameCategory.Racing },
        { "rpg", GameCategory.RPG },
        { "role-playing", GameCategory.RPG },
        { "roleplaying", GameCategory.RPG },
        { "souls", GameCategory.RPG },
        { "strategy", GameCategory.Strategy },
        { "rts", GameCategory.Strategy },
        { "tactics", GameCategory.Strategy },
        { "adventure", GameCategory.Adventure },
        { "sim", GameCategory.Simulation },
        { "simulation", GameCategory.Simulation },
        { "sport", GameCategory.Sports },
        { "football", GameCategory.Sports },
        { "basketball", GameCategory.Sports },
        { "soccer", GameCategory.Sports },
        { "puzzle", GameCategory.Puzzle },
        { "logic", GameCategory.Puzzle },
        { "horror", GameCategory.Horror },
        { "scary", GameCategory.Horror },
        { "zombie", GameCategory.Horror },
        { "platformer", GameCategory.Platformer },
        { "platform", GameCategory.Platformer },
        { "jump", GameCategory.Platformer }
    };

    private async Task DownloadCategoriesAsync(
        string gameName,
        string gameFolder,
        AppSettings settings,
        bool overwriteExisting,
        SteamGameLookupContext? steamContext,
        CancellationToken cancellationToken)
    {
        string catFile = GameMetadataStorage.GetCategoriesPath(gameFolder, _customMetadataRootPath);
        string? existing = GameMetadataStorage.ResolveOrMigrateFile(
            Path.Combine(gameFolder, GameMetadataStorage.CategoriesFileName),
            catFile,
            _logger);
        if (existing is not null && !overwriteExisting)
        {
            return;
        }

        try
        {
            List<GameCategory> categories = [];
            bool steamNetworkFailed = false;
            if (settings.UseSteamMetadataSource)
            {
                string? appId = await GetOrResolveSteamAppIdAsync(gameName, settings, steamContext, cancellationToken).ConfigureAwait(false);
                if (appId != null)
                {
                    (JsonElement? data, bool networkFailed) = await GetOrFetchSteamAppDetailsAsync(appId, steamContext, cancellationToken).ConfigureAwait(false);
                    steamNetworkFailed = networkFailed;
                    if (data.HasValue)
                    {
                        categories = ExtractSteamCategoriesFromData(data.Value);
                    }
                }
                else
                {
                    steamNetworkFailed = steamContext?.AppIdNetworkFailed ?? false;
                }
            }

            if (categories.Count == 0)
            {
                categories = FallbackExtractCategories(gameName, gameFolder);
            }

            if (categories.Count == 0 && steamNetworkFailed)
            {
                return;
            }

            if (categories.Count == 0)
            {
                categories.Add(GameCategory.Uncategorized);
            }

            categories = categories.Distinct().ToList();
            string? dir = Path.GetDirectoryName(catFile);
            if (!string.IsNullOrEmpty(dir))
            {
                _ = Directory.CreateDirectory(dir);
            }

            await File.WriteAllLinesAsync(catFile, categories.Select(c => c.ToString()), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or UnauthorizedAccessException or InvalidOperationException or KeyNotFoundException or ArgumentException or SecurityException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            _logger.LogWarning(ex, "Failed to download categories for {GameName}", gameName);
        }
    }

    private static List<GameCategory> ExtractSteamCategoriesFromData(JsonElement data)
    {
        List<GameCategory> categories = [];
        if (data.TryGetProperty("genres", out JsonElement genresArray) && genresArray.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement genre in genresArray.EnumerateArray())
            {
                if (genre.TryGetProperty("description", out JsonElement descProp))
                {
                    string? genreDesc = descProp.GetString();
                    if (genreDesc != null)
                    {
                        GameCategory mapped = MapSteamGenreToCore(genreDesc);
                        if (mapped != GameCategory.Uncategorized)
                        {
                            categories.Add(mapped);
                        }
                    }
                }
            }

            if (categories.Count > 1 && categories.Contains(GameCategory.RPG))
            {
                categories = categories.OrderBy(c => c == GameCategory.RPG ? 0 : 1).ToList();
            }
        }

        return categories;
    }

    private static GameCategory MapSteamGenreToCore(string steamGenre)
    {
        return steamGenre.ToUpperInvariant() switch
        {
            var s when s.Contains("SHOOT", StringComparison.OrdinalIgnoreCase) || s.Contains("FPS", StringComparison.OrdinalIgnoreCase) => GameCategory.Shooter,
            "RPG" => GameCategory.RPG,
            var s when s.Contains("ROLE-PLAYING", StringComparison.OrdinalIgnoreCase) => GameCategory.RPG,
            "STRATEGY" => GameCategory.Strategy,
            "ADVENTURE" => GameCategory.Adventure,
            "ACTION" => GameCategory.Adventure,
            "SIMULATION" => GameCategory.Simulation,
            "RACING" => GameCategory.Racing,
            "SPORTS" => GameCategory.Sports,
            var s when s.Contains("PUZZLE", StringComparison.OrdinalIgnoreCase) => GameCategory.Puzzle,
            var s when s.Contains("HORROR", StringComparison.OrdinalIgnoreCase) => GameCategory.Horror,
            var s when s.Contains("PLATFORMER", StringComparison.OrdinalIgnoreCase) => GameCategory.Platformer,
            var s when KeywordCategoryMapping.TryGetValue(s, out GameCategory mappedCategory) => mappedCategory,
            _ => GameCategory.Uncategorized
        };
    }

    private static List<GameCategory> FallbackExtractCategories(string gameName, string gameFolder)
    {
        List<GameCategory> categories = [];
        foreach (KeyValuePair<string, GameCategory> kvp in KeywordCategoryMapping)
        {
            if (gameName.Contains(kvp.Key, StringComparison.OrdinalIgnoreCase))
            {
                categories.Add(kvp.Value);
            }
        }

        string folderName = Path.GetFileName(gameFolder);
        if (!folderName.Equals(gameName, StringComparison.OrdinalIgnoreCase))
        {
            foreach (KeyValuePair<string, GameCategory> kvp in KeywordCategoryMapping)
            {
                if (folderName.Contains(kvp.Key, StringComparison.OrdinalIgnoreCase))
                {
                    categories.Add(kvp.Value);
                }
            }
        }

        return categories.Distinct().ToList();
    }
}

