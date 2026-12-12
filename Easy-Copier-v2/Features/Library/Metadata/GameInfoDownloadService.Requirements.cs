using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using EasyCopier.Features.Library.Scanning;
using EasyCopier.Shared.Configuration;
using Microsoft.Extensions.Logging;

namespace EasyCopier.Features.Library.Metadata;

/// <summary>
/// Partial class implementation of <see cref="GameInfoDownloadService"/> handling PC system requirements lookup and formatting.
/// </summary>
public sealed partial class GameInfoDownloadService
{
    private async Task<string?> GetOrResolveSteamAppIdAsync(
        string gameName,
        AppSettings settings,
        SteamGameLookupContext? context,
        CancellationToken cancellationToken)
    {
        if (context is not null && context.AppIdResolved)
        {
            return context.AppId;
        }

        (string? appId, bool networkFailed) = await FetchSteamAppIdWithStatusAsync(gameName, settings, cancellationToken).ConfigureAwait(false);
        if (context is not null)
        {
            context.AppId = appId;
            context.AppIdNetworkFailed = networkFailed;
            context.AppIdResolved = true;
        }

        return appId;
    }

    private async Task<(JsonElement? Data, bool NetworkFailed)> GetOrFetchSteamAppDetailsAsync(
        string appId,
        SteamGameLookupContext? context,
        CancellationToken cancellationToken)
    {
        if (context is not null && context.AppDetailsFetched)
        {
            return (ExtractSteamAppData(context.AppDetailsDoc, appId), context.AppDetailsNetworkFailed);
        }

        Uri url = new($"https://store.steampowered.com/api/appdetails?appids={appId}");
        JsonDocument? doc = null;
        bool networkFailed = false;

        try
        {
            using HttpResponseMessage response = await SendThrottledGetAsync(url, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                string content = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                doc = JsonDocument.Parse(content);
            }
            else if (IsTransientStatus(response.StatusCode))
            {
                networkFailed = true;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            networkFailed = true;
            _logger.LogWarning(ex, "Steam appdetails request failed for appId {AppId}", appId);
        }
        catch (Exception ex) when (ex is JsonException or UnauthorizedAccessException or InvalidOperationException or KeyNotFoundException)
        {
            _logger.LogWarning(ex, "Steam appdetails parse failed for appId {AppId}", appId);
        }

        if (context is not null)
        {
            context.AppDetailsDoc?.Dispose();
            context.AppDetailsDoc = doc;
            context.AppDetailsNetworkFailed = networkFailed;
            context.AppDetailsFetched = true;
            return (ExtractSteamAppData(doc, appId), networkFailed);
        }

        try
        {
            return (ExtractSteamAppData(doc, appId), networkFailed);
        }
        finally
        {
            // Callers passing null context don't retain the JsonDocument; SteamAppDetails isn't used across methods without context.
        }
    }

    private static JsonElement? ExtractSteamAppData(JsonDocument? doc, string appId)
    {
        if (doc is null
            || !doc.RootElement.TryGetProperty(appId, out JsonElement appData)
            || !appData.TryGetProperty("success", out JsonElement successProp)
            || !successProp.GetBoolean()
            || !appData.TryGetProperty("data", out JsonElement data))
        {
            return null;
        }

        return data.Clone();
    }

    private async Task<(Dictionary<string, Dictionary<string, string>>? Requirements, bool NetworkFailed)> FetchSteamRequirementsAsync(
        string gameName,
        AppSettings settings,
        SteamGameLookupContext? steamContext,
        CancellationToken cancellationToken)
    {
        string? appId = await GetOrResolveSteamAppIdAsync(gameName, settings, steamContext, cancellationToken).ConfigureAwait(false);
        if (appId == null)
        {
            return (null, steamContext?.AppIdNetworkFailed ?? false);
        }

        (JsonElement? data, bool networkFailed) = await GetOrFetchSteamAppDetailsAsync(appId, steamContext, cancellationToken).ConfigureAwait(false);
        if (!data.HasValue)
        {
            return (null, networkFailed);
        }

        Dictionary<string, Dictionary<string, string>> requirements = [];

        if (data.Value.TryGetProperty("pc_requirements", out JsonElement pcReqs)
            && pcReqs.ValueKind == JsonValueKind.Object)
        {
            if (pcReqs.TryGetProperty("minimum", out JsonElement minProp)
                && minProp.ValueKind == JsonValueKind.String)
            {
                Dictionary<string, string> parsed = ParseSteamRequirements(minProp.GetString());
                if (parsed.Count > 0)
                {
                    requirements["minimum"] = parsed;
                }
            }

            if (pcReqs.TryGetProperty("recommended", out JsonElement recProp)
                && recProp.ValueKind == JsonValueKind.String)
            {
                Dictionary<string, string> parsed = ParseSteamRequirements(recProp.GetString());
                if (parsed.Count > 0)
                {
                    requirements["recommended"] = parsed;
                }
            }
        }

        return (requirements.Count > 0 ? requirements : null, networkFailed);
    }

    internal static Dictionary<string, string> ParseSteamRequirements(string? html)
    {
        Dictionary<string, string> specs = [];
        if (string.IsNullOrWhiteSpace(html))
        {
            return specs;
        }

        string normalized = HtmlLineBreakRegex().Replace(html, "\n");
        string text = HtmlTagRegex().Replace(normalized, string.Empty);
        text = WebUtility.HtmlDecode(text);
        text = MultiNewlineRegex().Replace(text, "\n").Trim();
        string[] lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        foreach (string line in lines)
        {
            string t = line.Trim();
            if (string.IsNullOrEmpty(t))
            {
                continue;
            }

            if (CpuPrefixRegex().Match(t) is { Success: true } cpuMatch)
            {
                _ = specs.TryAdd("CPU", cpuMatch.Groups[1].Value.Trim());
            }
            else if (GpuPrefixRegex().Match(t) is { Success: true } gpuMatch)
            {
                _ = specs.TryAdd("GPU", gpuMatch.Groups[1].Value.Trim());
            }
            else if (RamPrefixRegex().Match(t) is { Success: true } ramMatch)
            {
                _ = specs.TryAdd("RAM", ramMatch.Groups[1].Value.Trim());
            }
            else if (StoragePrefixRegex().Match(t) is { Success: true } storageMatch)
            {
                _ = specs.TryAdd("Storage", storageMatch.Groups[1].Value.Trim());
            }
            else if (DirectXPrefixRegex().IsMatch(t))
            {
                continue;
            }
            else if (CpuSpecRegex().IsMatch(t))
            {
                _ = specs.TryAdd("CPU", t);
            }
            else if (GpuSpecRegex().IsMatch(t))
            {
                _ = specs.TryAdd("GPU", t);
            }
            else if (RamSpecRegex().IsMatch(t))
            {
                _ = specs.TryAdd("RAM", t);
            }
            else if (StorageSpecRegex().IsMatch(t))
            {
                _ = specs.TryAdd("Storage", t);
            }
        }

        return specs;
    }

    [GeneratedRegex(@"<(?:br\s*/?|/li|/p|/div)\s*>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlLineBreakRegex();

    [GeneratedRegex("\n+")]
    private static partial Regex MultiNewlineRegex();

    [GeneratedRegex(@"^(?:Processor|CPU)\s*:\s*(.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex CpuPrefixRegex();

    [GeneratedRegex(@"^(?:Graphics|GPU|Video(?:\s+Card)?)\s*:\s*(.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex GpuPrefixRegex();

    [GeneratedRegex(@"^(?:Memory|RAM)\s*:\s*(.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex RamPrefixRegex();

    [GeneratedRegex(@"^(?:Storage|Hard\s+Drive|Disk\s+Space)\s*:\s*(.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex StoragePrefixRegex();

    [GeneratedRegex(@"^DirectX\s*:", RegexOptions.IgnoreCase)]
    private static partial Regex DirectXPrefixRegex();

    [GeneratedRegex(@"\b(?:cpu|processor)\b", RegexOptions.IgnoreCase)]
    private static partial Regex CpuSpecRegex();

    [GeneratedRegex(@"\b(?:gpu|graphics|video\s+card)\b", RegexOptions.IgnoreCase)]
    private static partial Regex GpuSpecRegex();

    [GeneratedRegex(@"\b(?:memory|ram)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RamSpecRegex();

    [GeneratedRegex(@"\b(?:storage|hard\s+drive|disk\s+space)\b", RegexOptions.IgnoreCase)]
    private static partial Regex StorageSpecRegex();

    private static string FormatRequirements(string gameName, Dictionary<string, Dictionary<string, string>> requirements)
    {
        StringBuilder sb = new();
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"SYSTEM REQUIREMENTS FOR: {gameName}");
        _ = sb.AppendLine(new string('=', 70));
        _ = sb.AppendLine();

        _ = sb.AppendLine("MINIMUM REQUIREMENTS:");
        _ = sb.AppendLine(new string('-', 70));
        if (!requirements.TryGetValue("minimum", out Dictionary<string, string>? minSpecs))
        {
            minSpecs = [];
        }

        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"CPU: {(minSpecs.TryGetValue("CPU", out string? cpu) ? cpu : "Not available")}");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"GPU: {(minSpecs.TryGetValue("GPU", out string? gpu) ? gpu : "Not available")}");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"RAM: {(minSpecs.TryGetValue("RAM", out string? ram) ? ram : "Not available")}");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"Storage: {(minSpecs.TryGetValue("Storage", out string? storage) ? storage : "Not available")}");
        _ = sb.AppendLine();

        _ = sb.AppendLine("RECOMMENDED REQUIREMENTS:");
        _ = sb.AppendLine(new string('-', 70));
        if (!requirements.TryGetValue("recommended", out Dictionary<string, string>? recSpecs))
        {
            recSpecs = [];
        }

        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"CPU: {(recSpecs.TryGetValue("CPU", out string? rcpu) ? rcpu : "Not available")}");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"GPU: {(recSpecs.TryGetValue("GPU", out string? rgpu) ? rgpu : "Not available")}");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"RAM: {(recSpecs.TryGetValue("RAM", out string? rram) ? rram : "Not available")}");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"Storage: {(recSpecs.TryGetValue("Storage", out string? rstorage) ? rstorage : "Not available")}");
        _ = sb.AppendLine();

        _ = sb.AppendLine(new string('-', 70));
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"Created on: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        _ = sb.AppendLine("Source: Fetched from Steam Web API");

        return sb.ToString();
    }

    private async Task<(string? AppId, bool NetworkFailed)> FetchSteamAppIdWithStatusAsync(
        string gameName,
        AppSettings settings,
        CancellationToken cancellationToken,
        string? scoreTitle = null)
    {
        if (string.IsNullOrWhiteSpace(gameName))
        {
            return (null, false);
        }

        string targetTitle = string.IsNullOrWhiteSpace(scoreTitle) ? GameTitleSanitizer.CleanTitle(gameName) : scoreTitle;
        if (string.IsNullOrWhiteSpace(targetTitle))
        {
            targetTitle = gameName;
        }

        IReadOnlyList<string> candidates = GameTitleSanitizer.GenerateSearchCandidates(gameName);
        string? bestAppId = null;
        double bestScore = 0.0;
        bool anyNetworkFailure = false;

        foreach (string candidate in candidates)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            if (settings.UseSteamMetadataSource)
            {
                try
                {
                    Uri searchAppsUrl = new($"https://steamcommunity.com/actions/SearchApps/{Uri.EscapeDataString(candidate)}");
                    using HttpResponseMessage response = await SendThrottledGetAsync(searchAppsUrl, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
                    if (response.IsSuccessStatusCode)
                    {
                        string content = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                        using JsonDocument doc = JsonDocument.Parse(content);
                        if (doc.RootElement.ValueKind == JsonValueKind.Array)
                        {
                            foreach (JsonElement item in doc.RootElement.EnumerateArray())
                            {
                                if (item.TryGetProperty("name", out JsonElement nameProp) && item.TryGetProperty("appid", out JsonElement appidProp))
                                {
                                    string? appName = nameProp.GetString();
                                    string? appId = appidProp.GetString();
                                    if (!string.IsNullOrEmpty(appName) && !string.IsNullOrEmpty(appId))
                                    {
                                        double score = GameTitleSanitizer.ComputeMatchScore(targetTitle, appName);
                                        if (score > bestScore && score >= 0.55)
                                        {
                                            bestScore = score;
                                            bestAppId = appId;
                                            if (score >= 0.95)
                                            {
                                                return (bestAppId, false);
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                    else if (IsTransientStatus(response.StatusCode))
                    {
                        anyNetworkFailure = true;
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException
                    || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
                {
                    anyNetworkFailure = true;
                    _logger.LogDebug(ex, "Steam Community SearchApps failed for candidate: {Candidate}", candidate);
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
                {
                    _logger.LogDebug(ex, "Steam Community SearchApps failed for candidate: {Candidate}", candidate);
                }

                if (bestScore >= 0.85 && bestAppId != null)
                {
                    return (bestAppId, false);
                }

                try
                {
                    Uri storeSearchUrl = new($"https://store.steampowered.com/api/storesearch/?term={Uri.EscapeDataString(candidate)}&l=english&cc=US");
                    using HttpResponseMessage storeResp = await SendThrottledGetAsync(storeSearchUrl, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
                    if (storeResp.IsSuccessStatusCode)
                    {
                        string storeContent = await storeResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                        using JsonDocument storeDoc = JsonDocument.Parse(storeContent);
                        if (storeDoc.RootElement.TryGetProperty("items", out JsonElement items) && items.GetArrayLength() > 0)
                        {
                            foreach (JsonElement item in items.EnumerateArray())
                            {
                                if (item.TryGetProperty("name", out JsonElement nameProp) && item.TryGetProperty("id", out JsonElement idProp))
                                {
                                    string? appName = nameProp.GetString();
                                    int appId = idProp.GetInt32();
                                    if (!string.IsNullOrEmpty(appName) && appId > 0)
                                    {
                                        double score = GameTitleSanitizer.ComputeMatchScore(targetTitle, appName);
                                        if (score > bestScore && score >= 0.55)
                                        {
                                            bestScore = score;
                                            bestAppId = appId.ToString(CultureInfo.InvariantCulture);
                                            if (score >= 0.95)
                                            {
                                                return (bestAppId, false);
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                    else if (IsTransientStatus(storeResp.StatusCode))
                    {
                        anyNetworkFailure = true;
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException
                    || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
                {
                    anyNetworkFailure = true;
                    _logger.LogDebug(ex, "Steam Store search failed for candidate: {Candidate}", candidate);
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
                {
                    _logger.LogDebug(ex, "Steam Store search failed for candidate: {Candidate}", candidate);
                }

                if (bestScore >= 0.80 && bestAppId != null)
                {
                    return (bestAppId, false);
                }
            }

            if (settings.UseCheapSharkMetadataSource)
            {
                try
                {
                    Uri cheapSharkUrl = new($"https://www.cheapshark.com/api/1.0/games?title={Uri.EscapeDataString(candidate)}&limit=5");
                    using HttpResponseMessage csResp = await SendThrottledGetAsync(cheapSharkUrl, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
                    if (csResp.IsSuccessStatusCode)
                    {
                        string csContent = await csResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                        using JsonDocument csDoc = JsonDocument.Parse(csContent);
                        if (csDoc.RootElement.ValueKind == JsonValueKind.Array)
                        {
                            foreach (JsonElement item in csDoc.RootElement.EnumerateArray())
                            {
                                if (item.TryGetProperty("external", out JsonElement extProp) && item.TryGetProperty("steamAppID", out JsonElement steamProp))
                                {
                                    string? extName = extProp.GetString();
                                    string? steamId = steamProp.GetString();
                                    if (!string.IsNullOrEmpty(extName) && !string.IsNullOrEmpty(steamId) && steamId != "0")
                                    {
                                        double score = GameTitleSanitizer.ComputeMatchScore(targetTitle, extName);
                                        if (score > bestScore && score >= 0.60)
                                        {
                                            bestScore = score;
                                            bestAppId = steamId;
                                            if (score >= 0.95)
                                            {
                                                return (bestAppId, false);
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException or KeyNotFoundException or FormatException or IOException
                    || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
                {
                    _logger.LogDebug(ex, "CheapShark AppId lookup failed for candidate: {Candidate}", candidate);
                }
            }

            if (bestAppId != null && bestScore >= 0.65)
            {
                return (bestAppId, false);
            }
        }

        return (bestAppId, bestAppId is null && anyNetworkFailure);
    }
}

