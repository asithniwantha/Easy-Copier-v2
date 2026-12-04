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
            if (settings.UseSteamMetadataSource)
            {
                string? appId = await FetchSteamAppIdAsync(gameName, settings, cancellationToken).ConfigureAwait(false);
                if (appId != null)
                {
                    categories = await FetchSteamCategoriesAsync(appId, cancellationToken).ConfigureAwait(false);
                }
            }

            if (categories.Count == 0)
            {
                categories = FallbackExtractCategories(gameName, gameFolder);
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
            || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            _logger.LogWarning(ex, "Failed to download categories for {GameName}", gameName);
        }
    }

    private async Task<List<GameCategory>> FetchSteamCategoriesAsync(string appId, CancellationToken cancellationToken)
    {
        List<GameCategory> categories = [];
        Uri url = new($"https://store.steampowered.com/api/appdetails?appids={appId}");
        try
        {
            using HttpResponseMessage response = await SendThrottledGetAsync(url, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                string content = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                using JsonDocument doc = JsonDocument.Parse(content);
                if (doc.RootElement.TryGetProperty(appId, out JsonElement appData)
                    && appData.GetProperty("success").GetBoolean())
                {
                    JsonElement data = appData.GetProperty("data");
                    if (data.TryGetProperty("genres", out JsonElement genresArray))
                    {
                        foreach (JsonElement genre in genresArray.EnumerateArray())
                        {
                            string? genreDesc = genre.GetProperty("description").GetString();
                            if (genreDesc != null)
                            {
                                GameCategory mapped = MapSteamGenreToCore(genreDesc);
                                if (mapped != GameCategory.Uncategorized)
                                {
                                    categories.Add(mapped);
                                }
                            }
                        }

                        if (categories.Count > 1 && categories.Contains(GameCategory.RPG))
                        {
                            categories = categories.OrderBy(c => c == GameCategory.RPG ? 0 : 1).ToList();
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or UnauthorizedAccessException or InvalidOperationException or KeyNotFoundException
            || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            _logger.LogWarning(ex, "Steam Categories fetch failed for appId {AppId}", appId);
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

