using System.Collections.Concurrent;
using RML.Core.Api;
using RML.Core.Modding;
using RML.Logging;
using Roblox;

namespace DiscordRpc;

[Mod(
    "discord-rpc-dotnet",
    "1.0.0",
    Author = "Revolution",
    Description = "Discord Rich Presence for Roblox Studio")]
public sealed class DiscordRpc : ModBase, IDataModelAware
{
    /// <summary>How often the place id is read again while it is still 0.</summary>
    private static readonly TimeSpan PlaceIdPoll = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// How long a place may take to report its id. A cloud place's edit DataModel exists before the
    /// place has downloaded and reads PlaceId 0 until then; a local file never gets one.
    /// </summary>
    private static readonly TimeSpan PlaceIdWait = TimeSpan.FromSeconds(10);

    private readonly ConcurrentDictionary<DataModel, CancellationTokenSource> _placeIdWaits = new();
    private DiscordPresenceService? _presence;

    public static ILogger Logger { get; } = Log.CreateLogger("DiscordRPC");

    public void OnDataModelLoaded(DataModel game, DataModelType dataModelType)
    {
        if (_presence is null) return;

        var playTesting = dataModelType is DataModelType.Client or DataModelType.Server;
        var unloaded = new CancellationTokenSource();
        if (_placeIdWaits.TryGetValue(game, out var previous)) previous.Cancel();
        _placeIdWaits[game] = unloaded;

        Task.Run(() => PublishPlaceAsync(game, playTesting, unloaded));
    }

    public void OnDataModelUnloaded(DataModel game, DataModelType dataModelType)
    {
        // Stops a wait for the place id before the DataModel it reads goes away.
        if (_placeIdWaits.TryRemove(game, out var wait)) wait.Cancel();

        _presence?.SetIdle();
    }

    public override int OnLoad()
    {
        _presence = new DiscordPresenceService();
        _presence.SetIdle();
        return 0;
    }

    public override void OnUnload()
    {
        _presence?.Dispose();
        _presence = null;
    }

    /// <summary>
    /// Publishes the place one second after its DataModel loads, as before, and when the id was
    /// still 0 keeps reading it for <see cref="PlaceIdWait"/>: the untitled presence stands in until
    /// the real id arrives, and stays for a local file that never gets one.
    /// </summary>
    private async Task PublishPlaceAsync(DataModel game, bool playTesting, CancellationTokenSource unloaded)
    {
        try
        {
            await Task.Delay(1000, unloaded.Token).ConfigureAwait(false);

            var placeId = game.PlaceId;
            await UpdatePresenceAsync(placeId, playTesting).ConfigureAwait(false);
            if (placeId > 0) return;

            var deadline = DateTime.UtcNow + PlaceIdWait;
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(PlaceIdPoll, unloaded.Token).ConfigureAwait(false);

                placeId = game.PlaceId;
                if (placeId <= 0) continue;

                Logger.Info($"Place id {placeId} arrived after the DataModel loaded; updating the presence.");
                await UpdatePresenceAsync(placeId, playTesting).ConfigureAwait(false);
                return;
            }
        }
        catch (OperationCanceledException)
        {
            // The DataModel unloaded or loaded again; nothing of it is read from here on.
        }
        finally
        {
            // Not disposed: the unload hook may still cancel it, and a bare source holds nothing.
            _placeIdWaits.TryRemove(new KeyValuePair<DataModel, CancellationTokenSource>(game, unloaded));
        }
    }

    private async Task UpdatePresenceAsync(long placeId, bool playTesting)
    {
        try
        {
            var info = await RobloxPlaceInfo.FetchAsync(placeId).ConfigureAwait(false);
            var name = info?.Name ?? "an untitled place";
            var thumbnail = info?.ThumbnailUrl;

            if (_presence is null) return;

            if (playTesting)
                _presence.SetPlayTesting(name, thumbnail);
            else
                _presence.SetEditing(name, thumbnail);
        }
        catch (Exception ex)
        {
            Logger.Error($"Failed to update presence: {ex.Message}");
        }
    }
}