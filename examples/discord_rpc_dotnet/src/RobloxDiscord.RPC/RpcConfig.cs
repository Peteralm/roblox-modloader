namespace DiscordRpc;

/// <summary>
/// What the card may show, read from <c>config.json</c> in the mod's data folder. Every field
/// has a default, so a missing file or a missing field leaves that feature on.
/// </summary>
public sealed class RpcConfig
{
    /// <summary>Name the open script ("Editing AIController"); off shows "Scripting".</summary>
    public bool ShowScriptName { get; set; } = true;

    /// <summary>Add a "Play on Roblox" button when the place is a public game.</summary>
    public bool ShowGameButton { get; set; } = true;

    /// <summary>Show how many people are playing the game, on the place icon's tooltip.</summary>
    public bool ShowPlayerCount { get; set; } = true;

    /// <summary>Minutes without a key press or mouse move before the card says Idle; 0 never does.</summary>
    public int IdleAfterMinutes { get; set; } = 10;
}
