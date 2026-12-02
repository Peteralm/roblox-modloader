using RML.Core.Api;
using RML.Core.Modding;
using RML.Logging;
using Roblox;

namespace DiscordRpc;

[Mod(
    "discord-rpc-dotnet",
    "1.2.0",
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

    // What the open place is doing, read every EditPollEvery by a background loop: the script
    // open in Studio, how long since the last key or mouse move, and the game's live numbers.
    private RpcConfig _config = new();
    private CancellationTokenSource? _editPoll;
    private StudioActivity _editActivity = StudioActivity.Building;
    private DateTime _editActivitySince = DateTime.UtcNow;
    private string? _script;
    private GameStats? _stats;
    private bool _scriptUnavailable;

    /// <summary>How often the open place is looked at for the script, focus and numbers.</summary>
    private static readonly TimeSpan EditPollEvery = TimeSpan.FromSeconds(2);

    /// <summary>How often the game's player count is fetched from Roblox.</summary>
    private static readonly TimeSpan StatsEvery = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Asks Studio which script tab is in front. StudioService is plugin-level, so a failure
    /// comes back as a string starting "!error: " instead of an error and turns the feature off once.
    /// </summary>
    private const string ActiveScriptSource = """
        local ok, result = pcall(function()
            local script = game:GetService("StudioService").ActiveScript
            return script and script.Name or ""
        end)
        if ok then return result end
        return "!error: " .. tostring(result)
        """;

    public static ILogger Logger { get; } = Log.CreateLogger("DiscordRPC");

    public override int OnLoad()
    {
        lock (_gate)
        {
            LoadConfigLocked();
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
            _editPoll?.Cancel();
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
                _place = null;
                _script = null;
                _stats = null;
                SetEditActivityLocked(StudioActivity.Building, force: true);
                StartLookupLocked(game);
                StartEditPollLocked();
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
                _editPoll?.Cancel();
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

        var stats = _config.ShowPlayerCount ? _stats : null;
        var button = _config.ShowGameButton;

        if (_playing)
            _presence.Show(new Card(StudioActivity.Playtesting, _place, _playSince, null, stats, button));
        else if (_edit is not null)
            _presence.Show(new Card(_editActivity, _place, _editActivitySince,
                _config.ShowScriptName ? _script : null, stats, button));
        else
            _presence.Show(new Card(StudioActivity.StartPage, null, _startPageSince));
    }

    private void LoadConfigLocked()
    {
        var context = ModContext.ForType(typeof(DiscordRpc));
        if (context is null) return;

        _config = context.LoadConfig<RpcConfig>();
        // Writes the file with every option, so the defaults are there to edit.
        context.SaveConfig(_config);
    }

    /// <summary>Changes what the open place is doing; the timer restarts only on a change.</summary>
    private void SetEditActivityLocked(StudioActivity activity, bool force = false)
    {
        if (!force && activity == _editActivity) return;

        _editActivity = activity;
        _editActivitySince = DateTime.UtcNow;
    }

    private void StartEditPollLocked()
    {
        _editPoll?.Cancel();
        var poll = new CancellationTokenSource();
        _editPoll = poll;

        Task.Run(() => PollEditAsync(poll.Token));
    }

    /// <summary>
    /// Every <see cref="EditPollEvery"/>: which script is open (Building when none, Scripting
    /// when one is), whether nobody has touched the keyboard or mouse long enough to call it Idle, and every
    /// <see cref="StatsEvery"/> how many people play the game.
    /// </summary>
    private async Task PollEditAsync(CancellationToken cancel)
    {
        var nextStats = DateTime.UtcNow;

        try
        {
            while (true)
            {
                await Task.Delay(EditPollEvery, cancel).ConfigureAwait(false);

                bool playing;
                PlaceInfo? place;
                lock (_gate)
                {
                    playing = _playing;
                    place = _place;
                }

                var script = playing ? null : await ReadActiveScriptAsync(cancel).ConfigureAwait(false);
                var away = StudioWindow.TimeSinceLastInput();

                GameStats? stats = null;
                if (_config.ShowPlayerCount && place is { IsPublished: true } && DateTime.UtcNow >= nextStats)
                {
                    nextStats = DateTime.UtcNow + StatsEvery;
                    stats = await RobloxPlaceInfo.FetchStatsAsync(place.UniverseId).ConfigureAwait(false);
                }

                lock (_gate)
                {
                    if (cancel.IsCancellationRequested) return;

                    if (stats is not null) _stats = stats;
                    if (!_playing) _script = script;

                    var idleAfter = TimeSpan.FromMinutes(Math.Max(0, _config.IdleAfterMinutes));
                    var idle = idleAfter > TimeSpan.Zero && !_playing && away >= idleAfter;

                    SetEditActivityLocked(idle
                        ? StudioActivity.Idle
                        : string.IsNullOrEmpty(_script) ? StudioActivity.Building : StudioActivity.Scripting);
                    PublishLocked();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The place closed.
        }
        catch (Exception ex)
        {
            Logger.Error($"Stopped following the open place: {ex.Message}");
        }
    }

    /// <summary>The name of the script tab in front, "" for none, null when it cannot be read.</summary>
    private async Task<string?> ReadActiveScriptAsync(CancellationToken cancel)
    {
        if (_scriptUnavailable) return null;

        try
        {
            var reply = LuauScriptManager.EvaluateAsync(DataModelType.Edit, ActiveScriptSource, "DiscordRpc.ActiveScript");
            _ = reply.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);

            var first = await Task.WhenAny(reply, Task.Delay(PlayCheckTimeout, cancel)).ConfigureAwait(false);
            if (first != reply || !reply.IsCompletedSuccessfully) return null;

            var name = reply.Result.AsString() ?? "";
            if (name.StartsWith("!error: ", StringComparison.Ordinal))
            {
                _scriptUnavailable = true;
                Logger.Warn($"Cannot read the open script, so the card will not name it: {name["!error: ".Length..]}");
                return null;
            }

            return name;
        }
        catch (Exception ex)
        {
            _scriptUnavailable = true;
            Logger.Warn($"Cannot read the open script, so the card will not name it: {ex.Message}");
            return null;
        }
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
