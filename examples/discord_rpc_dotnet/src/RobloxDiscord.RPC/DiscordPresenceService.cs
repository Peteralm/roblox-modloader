using DiscordRPC;

namespace DiscordRpc;

/// <summary>What Studio is doing, as the Discord card shows it.</summary>
internal enum StudioActivity
{
    StartPage,
    Editing,
    Playtesting
}

/// <summary>
/// Owns the Discord connection and turns one <see cref="StudioActivity"/> into the card:
/// the place name on the first line, the activity under it, a timer for the current activity,
/// the place's icon as the large image and an activity badge as the small one.
/// </summary>
internal sealed class DiscordPresenceService : IDisposable
{
    private const string ApplicationId = "1396335710755098757";

    /// <summary>
    /// The badges live in the fork's repository, pinned to the commit that added them, so the
    /// URL keeps working whatever happens to the branch. Discord fetches them through its proxy.
    /// </summary>
    private const string BadgeBase =
        "https://raw.githubusercontent.com/Peteralm/roblox-modloader/" + BadgeCommit +
        "/examples/discord_rpc_dotnet/assets/";

    private const string BadgeCommit = "95c9687719c9da66b8e8d14b529c172edfec7054";

    /// <summary>The application's own Roblox Studio artwork, for places without an icon.</summary>
    private const string StudioImageKey = "studio";

    private readonly DiscordRpcClient _client;
    private readonly object _gate = new();
    private string? _lastKey;

    public DiscordPresenceService()
    {
        _client = new DiscordRpcClient(ApplicationId);
        _client.OnReady += (_, e) => DiscordRpc.Logger.Info($"Connected to Discord as {e.User.Username}");
        _client.OnError += (_, e) => DiscordRpc.Logger.Error($"Discord error: {e.Message}");
        _client.Initialize();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            try
            {
                if (_client.IsDisposed) return;

                _client.ClearPresence();
                _client.Dispose();
            }
            catch (Exception ex)
            {
                DiscordRpc.Logger.Error($"Error during shutdown: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Shows <paramref name="activity"/> on <paramref name="place"/>, timed from
    /// <paramref name="since"/>. Repeating the card already shown is a no-op, so callers can
    /// publish on every change without resetting anything in Discord.
    /// </summary>
    public void Show(StudioActivity activity, PlaceInfo? place, DateTime since)
    {
        var presence = activity switch
        {
            StudioActivity.Editing => PlaceCard(place, "Editing", "editing", since),
            StudioActivity.Playtesting => PlaceCard(place, "Playtesting", "playtesting", since),
            _ => new RichPresence
            {
                Details = "On the start page",
                Timestamps = new Timestamps(since),
                Assets = new Assets { LargeImageKey = StudioImageKey, LargeImageText = "Roblox Studio" }
            }
        };

        var key = $"{presence.Details}|{presence.State}|{presence.Assets?.LargeImageKey}|{since:O}";

        lock (_gate)
        {
            if (_client.IsDisposed || key == _lastKey) return;

            _lastKey = key;
            _client.SetPresence(presence);
        }
    }

    private static RichPresence PlaceCard(PlaceInfo? place, string activity, string badge, DateTime since)
    {
        var name = place?.Name ?? "Opening a place";

        return new RichPresence
        {
            Details = name,
            State = activity,
            Timestamps = new Timestamps(since),
            Assets = new Assets
            {
                LargeImageKey = string.IsNullOrEmpty(place?.ImageUrl) ? StudioImageKey : place.ImageUrl,
                LargeImageText = name,
                SmallImageKey = BadgeBase + badge + ".png",
                SmallImageText = activity
            }
        };
    }
}
