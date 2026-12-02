using DiscordRPC;

namespace DiscordRpc;

/// <summary>What Studio is doing, as the Discord card shows it.</summary>
internal enum StudioActivity
{
    StartPage,
    Building,
    Scripting,
    Playtesting,
    Idle
}

/// <summary>
/// Everything one card shows. <see cref="Since"/> starts the timer; <see cref="Script"/> names
/// the open script while scripting; <see cref="Stats"/> feeds the place icon's tooltip.
/// </summary>
internal sealed record Card(
    StudioActivity Activity,
    PlaceInfo? Place,
    DateTime Since,
    string? Script = null,
    GameStats? Stats = null,
    bool GameButton = false);

/// <summary>
/// Owns the Discord connection and turns a <see cref="Card"/> into Rich Presence: the place on
/// the first line, what Studio is doing under it, a timer, the game's icon as the large image
/// and an activity badge as the small one, plus a "Play on Roblox" button for public games.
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

    private const string BadgeCommit = "cf76cefcc2085b0cec30a11e55b84e938a392b31";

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
    /// Shows <paramref name="card"/>. Repeating the card already shown is a no-op, so callers
    /// can publish on every change without Discord resetting anything.
    /// </summary>
    public void Show(Card card)
    {
        var presence = card.Activity == StudioActivity.StartPage ? StartPage(card) : PlaceCard(card);
        var key = string.Join('|',
            presence.Details, presence.State, presence.Assets?.LargeImageKey, presence.Assets?.LargeImageText,
            presence.Assets?.SmallImageKey, card.Since.ToString("O"), presence.Buttons?.Length ?? 0);

        lock (_gate)
        {
            if (_client.IsDisposed || key == _lastKey) return;

            _lastKey = key;
            _client.SetPresence(presence);
        }
    }

    private static RichPresence StartPage(Card card) => new()
    {
        Details = "On the start page",
        Timestamps = new Timestamps(card.Since),
        Assets = new Assets { LargeImageKey = StudioImageKey, LargeImageText = "Roblox Studio" }
    };

    private static RichPresence PlaceCard(Card card)
    {
        var place = card.Place;
        var name = place?.Name ?? "Opening a place";

        var (state, badge) = card.Activity switch
        {
            StudioActivity.Scripting => (card.Script is { Length: > 0 } script ? $"Editing {script}" : "Scripting", "scripting"),
            StudioActivity.Playtesting => ("Playtesting", "playtesting"),
            StudioActivity.Idle => ("Idle", "idle"),
            _ => ("Building", "editing")
        };

        var presence = new RichPresence
        {
            Details = Fit(name),
            State = Fit(state),
            Timestamps = new Timestamps(card.Since),
            Assets = new Assets
            {
                LargeImageKey = string.IsNullOrEmpty(place?.ImageUrl) ? StudioImageKey : place.ImageUrl,
                LargeImageText = Fit(Tooltip(name, card.Stats)),
                SmallImageKey = BadgeBase + badge + ".png",
                SmallImageText = state
            }
        };

        if (card.GameButton && place is { IsPublic: true, RootPlaceId: > 0 })
        {
            presence.Buttons =
            [
                new Button { Label = "Play on Roblox", Url = $"https://www.roblox.com/games/{place.RootPlaceId}" }
            ];
        }

        return presence;
    }

    /// <summary>"Tic Tac Toe AI · 12 playing · 1.4K visits", or just the name without numbers.</summary>
    private static string Tooltip(string name, GameStats? stats)
    {
        if (stats is null) return name;

        var parts = new List<string> { name };
        if (stats.Playing > 0) parts.Add($"{Short(stats.Playing)} playing");
        if (stats.Visits > 0) parts.Add($"{Short(stats.Visits)} visits");
        return string.Join(" · ", parts);
    }

    private static string Short(long n) => n switch
    {
        >= 1_000_000 => $"{n / 1_000_000.0:0.#}M",
        >= 1_000 => $"{n / 1_000.0:0.#}K",
        _ => n.ToString()
    };

    /// <summary>Discord rejects text over 128 bytes; long place or script names get an ellipsis.</summary>
    private static string Fit(string text)
    {
        if (System.Text.Encoding.UTF8.GetByteCount(text) <= 128) return text;

        var cut = text;
        while (System.Text.Encoding.UTF8.GetByteCount(cut + "…") > 128) cut = cut[..^1];
        return cut + "…";
    }
}
