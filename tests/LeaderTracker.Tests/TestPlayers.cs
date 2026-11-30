namespace GunGame;

// Minimal stand-ins for the game types. The tests compile the production tracker
// and candidate selection directly, without CounterStrikeSharp or a game server.
internal sealed class GGPlayer(string name, uint level, bool participating = true)
{
    internal string PlayerName { get; } = name;
    internal uint Level { get; set; } = level;
    internal bool LeaderParticipant { get; set; } = participating;
}

internal sealed class PlayerManager
{
    internal Dictionary<int, GGPlayer> Players { get; } = new();
    internal int Searches { get; private set; }

    internal GGPlayer? FindLeaderCandidate(GGPlayer? previousLeader = null)
    {
        Searches++;
        return LeaderTracker.FindCandidate(Players.Values, previousLeader);
    }
}
