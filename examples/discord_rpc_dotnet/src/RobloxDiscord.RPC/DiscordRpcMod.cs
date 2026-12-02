using RML.Core.Api;
using RML.Core.Modding;
using RML.Logging;
using Roblox;

namespace DiscordRpc;

[Mod(
    "discord-rpc-dotnet",
    "1.1.0",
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

    private readonly object _gate = new();
    private DiscordPresenceService? _presence;

    // The open place. A playtest borrows it, so the card names the place the moment Play is
    // pressed instead of waiting for the play DataModels to learn their own id.
    private DataModel? _edit;
    private PlaceInfo? _place;
    private DateTime _editSince = DateTime.UtcNow;
    private CancellationTokenSource? _lookup;
    private DateTime _startPageSince = DateTime.UtcNow;

    // A playtest: one Play press loads a Server and a Client DataModel. The loader reports both
    // loads but not their end (it only notices a DataModel is gone when another of its type
    // replaces it), so a check in Luau on the play DataModel tells when Stop was pressed.
    private bool _playing;
    private DateTime _playSince;
    private CancellationTokenSource? _playWatch;

    /// <summary>How often the playtest is asked whether it still runs.</summary>
    private static readonly TimeSpan PlayCheckEvery = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How long a check may go unanswered before the playtest counts as stopped. A destroyed
    /// DataModel never runs the check, so its answer never comes.
    /// </summary>
    private static readonly TimeSpan PlayCheckTimeout = TimeSpan.FromSeconds(4);

    // The loader calls OnUnload whenever a DataModel goes away, including the play DataModels on
    // Stop, while the edit DataModel stays open. That OnUnload must keep the connection.
    private bool _playJustStopped;

    public static ILogger Logger { get; } = Log.CreateLogger("DiscordRPC");

    public override int OnLoad()
    {
        lock (_gate)
        {
            _presence ??= new DiscordPresenceService();
            PublishLocked();
        }

        return 0;
    }

    public override void OnUnload()
    {
        lock (_gate)
        {
            if (_playJustStopped && _edit is not null)
            {
                // Stop in a playtest: Studio is back in the open place, which the card now shows.
                _playJustStopped = false;
                return;
            }

            _lookup?.Cancel();
            _presence?.Dispose();
            _presence = null;
        }
    }

    public void OnDataModelLoaded(DataModel game, DataModelType dataModelType)
    {
        if (!Tracked(dataModelType)) return;

        lock (_gate)
        {
            _playJustStopped = false;

            if (dataModelType == DataModelType.Edit)
            {
                _edit = game;
                _editSince = DateTime.UtcNow;
                _place = null;
                StartLookupLocked(game);
            }
            else
            {
                if (!_playing) _playSince = DateTime.UtcNow;
                _playing = true;
                WatchPlaytestLocked(dataModelType);

                // A play session with no open place to borrow from names itself.
                if (_edit is null && _place is null) StartLookupLocked(game);
            }

            PublishLocked();
        }
    }

    public void OnDataModelUnloaded(DataModel game, DataModelType dataModelType)
    {
        if (!Tracked(dataModelType)) return;

        lock (_gate)
        {
            if (dataModelType == DataModelType.Edit)
            {
                _lookup?.Cancel();
                _playWatch?.Cancel();
                _edit = null;
                _place = null;
                _playing = false;
                _playJustStopped = false;
                _startPageSince = DateTime.UtcNow;
            }
            else
            {
                _playWatch?.Cancel();
                _playing = false;
                _playJustStopped = true;
                if (_edit is null) _place = null;
            }

            PublishLocked();
        }
    }

    /// <summary>
    /// The open place and the playtest's Client and Server. Studio also keeps a Standalone
    /// DataModel from startup, which is neither, and says nothing about what the user is doing.
    /// </summary>
    private static bool Tracked(DataModelType type) =>
        type is DataModelType.Edit or DataModelType.Client or DataModelType.Server;

    private void PublishLocked()
    {
        if (_presence is null) return;

        if (_playing)
            _presence.Show(StudioActivity.Playtesting, _place, _playSince);
        else if (_edit is not null)
            _presence.Show(StudioActivity.Editing, _place, _editSince);
        else
            _presence.Show(StudioActivity.StartPage, null, _startPageSince);
    }

    private void WatchPlaytestLocked(DataModelType playType)
    {
        _playWatch?.Cancel();
        var watch = new CancellationTokenSource();
        _playWatch = watch;

        Task.Run(() => WatchPlaytestAsync(playType, watch.Token));
    }

    /// <summary>
    /// Asks the play DataModel a trivial question every <see cref="PlayCheckEvery"/>; when one
    /// goes unanswered for <see cref="PlayCheckTimeout"/> the playtest has stopped and the card
    /// goes back to the open place. If the very first check fails, Luau is unavailable here and
    /// the playtest keeps its card until the next DataModel change.
    /// </summary>
    private async Task WatchPlaytestAsync(DataModelType playType, CancellationToken cancel)
    {
        try
        {
            var answered = false;
            while (true)
            {
                await Task.Delay(PlayCheckEvery, cancel).ConfigureAwait(false);

                var reply = LuauScriptManager.EvaluateAsync(playType, "return true", "DiscordRpc.PlaytestCheck");
                _ = reply.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);

                var first = await Task.WhenAny(reply, Task.Delay(PlayCheckTimeout, cancel)).ConfigureAwait(false);
                cancel.ThrowIfCancellationRequested();

                if (first == reply && reply.IsCompletedSuccessfully)
                {
                    answered = true;
                    continue;
                }

                if (!answered)
                {
                    Logger.Warn("Could not check the playtest from Luau; the card shows it until the next change.");
                    return;
                }

                break;
            }

            lock (_gate)
            {
                if (cancel.IsCancellationRequested) return;

                _playing = false;
                Logger.Info("The playtest stopped; the card shows the open place again.");
                PublishLocked();
            }
        }
        catch (OperationCanceledException)
        {
            // Another playtest or the end of the place replaced this watch.
        }
    }

    private static PlaceInfo? TryLocalName(DataModel game)
    {
        try
        {
            return PlaceInfo.Local(StudioWindow.PlaceName() ?? game.Name);
        }
        catch (Exception ex)
        {
            Logger.Error($"Failed to read the place name: {ex.Message}");
            return null;
        }
    }

    private void StartLookupLocked(DataModel game)
    {
        _lookup?.Cancel();
        var lookup = new CancellationTokenSource();
        _lookup = lookup;

        Task.Run(() => LookUpPlaceAsync(game, lookup.Token));
    }

    /// <summary>
    /// Names the place: its local name right away, then its published name and icon once its id
    /// is known. A cloud place reports its id a moment after its DataModel loads, so a 0 is read
    /// again every <see cref="PlaceIdPoll"/> for up to <see cref="PlaceIdWait"/>.
    /// </summary>
    private async Task LookUpPlaceAsync(DataModel game, CancellationToken cancel)
    {
        try
        {
            if (TryLocalName(game) is { } named) Apply(named, cancel);

            var placeId = game.PlaceId;
            var deadline = DateTime.UtcNow + PlaceIdWait;
            while (placeId <= 0 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(PlaceIdPoll, cancel).ConfigureAwait(false);
                placeId = game.PlaceId;

                // Studio titles the window once the place has opened.
                if (TryLocalName(game) is { } local) Apply(local, cancel);
            }

            if (placeId <= 0) return;

            var published = await RobloxPlaceInfo.FetchAsync(placeId).ConfigureAwait(false);
            if (published is not null) Apply(published, cancel);
        }
        catch (OperationCanceledException)
        {
            // The DataModel went away or another one replaced it.
        }
        catch (Exception ex)
        {
            Logger.Error($"Failed to name the place: {ex.Message}");
        }
    }

    private void Apply(PlaceInfo place, CancellationToken cancel)
    {
        lock (_gate)
        {
            if (cancel.IsCancellationRequested) return;
            if (_place is { ImageUrl: not null } && place.ImageUrl is null) return;
            if (_place == place) return;

            _place = place;
            PublishLocked();
        }
    }
}
