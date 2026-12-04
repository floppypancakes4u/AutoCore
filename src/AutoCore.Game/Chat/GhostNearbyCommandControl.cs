namespace AutoCore.Game.Chat;

using AutoCore.Game.Entities;

/// <summary>
/// Hook seam for /ghostnearby. AutoCore.Game cannot reference AutoCore.Sim, so the sector
/// host installs the toggle. Null means the command is unavailable on this process.
/// </summary>
public static class GhostNearbyCommandControl
{
    public static Func<Character, string> TryToggle { get; set; }
}
