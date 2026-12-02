using System.Collections.Concurrent;
using System.Text.Json;

namespace DiscordRpc;

/// <summary>
/// The place the card names. A published place also carries its game's ids, its icon, and
/// whether the game is public (which allows a "Play on Roblox" button).
/// </summary>
internal sealed record PlaceInfo(
    string Name,
    string? ImageUrl,
    long UniverseId = 0,
    long RootPlaceId = 0,
    bool IsPublic = false)
{
    public bool IsPublished => UniverseId > 0;

    /// <summary>
    /// A place that has no id yet, named after its DataModel: a local file shows its file name
    /// ("PartRain"), and a new place Studio still calls "Place1" shows as unsaved.
    /// </summary>
    public static PlaceInfo Local(string? dataModelName)
    {
        var name = (dataModelName ?? "").Trim();
        foreach (var extension in new[] { ".rbxlx", ".rbxl" })
        {
            if (name.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                name = name[..^extension.Length];
        }

        var unsaved = name.Length == 0
            || name.Equals("Game", StringComparison.OrdinalIgnoreCase)
            || (name.StartsWith("Place", StringComparison.Ordinal) && name[5..].All(char.IsDigit));

        return new PlaceInfo(unsaved ? "An unsaved place" : name, null);
    }
}

/// <summary>How many people are in the game right now and have ever visited it.</summary>
internal sealed record GameStats(long Playing, long Visits);

internal static class RobloxPlaceInfo
{
    /// <summary>Pages of a creator's public games read before giving up on finding one.</summary>
    private const int PublicGamePages = 6;

    private static readonly HttpClient Http = CreateClient();
    private static readonly ConcurrentDictionary<long, PlaceInfo> Cache = new();

    public static async Task<PlaceInfo?> FetchAsync(long placeId)
    {
        if (placeId <= 0) return null;

        if (Cache.TryGetValue(placeId, out var cached)) return cached;

        try
        {
            var universeId = await GetUniverseIdAsync(placeId).ConfigureAwait(false);
            if (universeId <= 0) return null;

            using var game = await GetJsonAsync($"https://games.roblox.com/v1/games?universeIds={universeId}")
                .ConfigureAwait(false);
            if (!FirstDataItem(game, out var item)) return null;

            var name = Str(item, "name") ?? $"Place {placeId}";
            var rootPlaceId = Long(item, "rootPlaceId");
            var thumbnail = await GetThumbnailAsync(universeId).ConfigureAwait(false);
            var isPublic = item.TryGetProperty("creator", out var creator)
                && await IsPublicAsync(universeId, Str(creator, "type"), Long(creator, "id")).ConfigureAwait(false);

            var info = new PlaceInfo(name, thumbnail, universeId, rootPlaceId > 0 ? rootPlaceId : placeId, isPublic);
            Cache[placeId] = info;
            return info;
        }
        catch (Exception ex)
        {
            DiscordRpc.Logger.Error($"Failed to resolve place {placeId}: {ex.Message}");
            return null;
        }
    }

    /// <summary>Live numbers for a published game; null when Roblox did not answer.</summary>
    public static async Task<GameStats?> FetchStatsAsync(long universeId)
    {
        try
        {
            using var game = await GetJsonAsync($"https://games.roblox.com/v1/games?universeIds={universeId}")
                .ConfigureAwait(false);
            return FirstDataItem(game, out var item)
                ? new GameStats(Long(item, "playing"), Long(item, "visits"))
                : null;
        }
        catch (Exception ex)
        {
            DiscordRpc.Logger.Warn($"Failed to read the game's player count: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// A game is public when its creator's public game list holds it. Asked without a login,
    /// Roblox lists only public games, so membership is the answer.
    /// </summary>
    private static async Task<bool> IsPublicAsync(long universeId, string? creatorType, long creatorId)
    {
        if (creatorId <= 0) return false;

        var list = creatorType == "Group"
            ? $"https://games.roblox.com/v2/groups/{creatorId}/gamesV2?accessFilter=Public&limit=100"
            : $"https://games.roblox.com/v2/users/{creatorId}/games?accessFilter=Public&limit=50";

        string? cursor = null;
        for (var page = 0; page < PublicGamePages; page++)
        {
            using var doc = await GetJsonAsync(cursor is null ? list : $"{list}&cursor={Uri.EscapeDataString(cursor)}")
                .ConfigureAwait(false);

            if (doc.RootElement.TryGetProperty("data", out var games) && games.ValueKind == JsonValueKind.Array)
            {
                foreach (var game in games.EnumerateArray())
                {
                    if (Long(game, "id") == universeId) return true;
                }
            }

            cursor = Str(doc.RootElement, "nextPageCursor");
            if (string.IsNullOrEmpty(cursor)) return false;
        }

        return false;
    }

    private static async Task<long> GetUniverseIdAsync(long placeId)
    {
        using var doc = await GetJsonAsync($"https://apis.roblox.com/universes/v1/places/{placeId}/universe")
            .ConfigureAwait(false);
        return Long(doc.RootElement, "universeId");
    }

    private static async Task<string?> GetThumbnailAsync(long universeId)
    {
        using var doc = await GetJsonAsync(
                $"https://thumbnails.roblox.com/v1/games/icons?universeIds={universeId}" +
                "&returnPolicy=PlaceHolder&size=512x512&format=Png&isCircular=false")
            .ConfigureAwait(false);

        return FirstDataItem(doc, out var item) ? Str(item, "imageUrl") : null;
    }

    private static async Task<JsonDocument> GetJsonAsync(string url)
    {
        await using var stream = await Http.GetStreamAsync(url).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream).ConfigureAwait(false);
    }

    private static string? Str(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static long Long(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.TryGetInt64(out var number)
            ? number
            : 0;

    private static bool FirstDataItem(JsonDocument doc, out JsonElement item)
    {
        if (doc.RootElement.TryGetProperty("data", out var data)
            && data.ValueKind == JsonValueKind.Array
            && data.GetArrayLength() > 0)
        {
            item = data[0];
            return true;
        }

        item = default;
        return false;
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("RML/1.0");
        return client;
    }
}
