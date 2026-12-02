using System.Collections.Concurrent;
using System.Text.Json;

namespace DiscordRpc;

internal sealed record PlaceInfo(string Name, string? ImageUrl)
{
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

internal static class RobloxPlaceInfo
{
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

            var name = await GetGameNameAsync(universeId).ConfigureAwait(false) ?? $"Place {placeId}";
            var thumbnail = await GetThumbnailAsync(universeId).ConfigureAwait(false);

            var info = new PlaceInfo(name, thumbnail);
            Cache[placeId] = info;
            return info;
        }
        catch (Exception ex)
        {
            DiscordRpc.Logger.Error($"Failed to resolve place {placeId}: {ex.Message}");
            return null;
        }
    }

    private static async Task<long> GetUniverseIdAsync(long placeId)
    {
        await using var stream = await Http
            .GetStreamAsync($"https://apis.roblox.com/universes/v1/places/{placeId}/universe")
            .ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream).ConfigureAwait(false);

        return doc.RootElement.TryGetProperty("universeId", out var id) && id.TryGetInt64(out var value)
            ? value
            : 0;
    }

    private static async Task<string?> GetGameNameAsync(long universeId)
    {
        await using var stream = await Http
            .GetStreamAsync($"https://games.roblox.com/v1/games?universeIds={universeId}")
            .ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream).ConfigureAwait(false);

        return FirstDataItem(doc, out var item) && item.TryGetProperty("name", out var name)
            ? name.GetString()
            : null;
    }

    private static async Task<string?> GetThumbnailAsync(long universeId)
    {
        await using var stream = await Http
            .GetStreamAsync(
                $"https://thumbnails.roblox.com/v1/games/icons?universeIds={universeId}" +
                "&returnPolicy=PlaceHolder&size=512x512&format=Png&isCircular=false")
            .ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream).ConfigureAwait(false);

        return FirstDataItem(doc, out var item) && item.TryGetProperty("imageUrl", out var url)
            ? url.GetString()
            : null;
    }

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