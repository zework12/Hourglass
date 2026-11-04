namespace Hourglass.Models;

/// <summary>
/// One game from Discord's own list of titles it recognises.
/// <see cref="RelativePath"/> is empty when Windows has no file to imitate — such a game
/// can only be announced over Discord's local pipe.
/// </summary>
public sealed record DiscordGame(
    string Id,
    string Name,
    string? RelativePath,
    string? Arguments)
{
    public bool HasFile => RelativePath is not null;

    public string Caption => RelativePath ?? "без файла, через RPC";
}

/// <summary>Which part of Discord's list a run walks through.</summary>
public enum DiscordGameScope
{
    /// <summary>Games with a Windows file: real processes, what Discord looks for first.</summary>
    Files,

    /// <summary>Those plus the rest, announced over the pipe.</summary>
    Everything,

    /// <summary>Only the games that have no Windows file.</summary>
    RpcOnly
}
