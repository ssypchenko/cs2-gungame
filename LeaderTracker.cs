namespace GunGame;

// The player's level is authoritative. Retain only the identity of the leader.
internal sealed class LeaderTracker(PlayerManager players)
{
    internal GGPlayer? Current { get; private set; }

    internal void Reset() => Current = null;

    internal void Initialise() => Current = players.FindLeaderCandidate();

    internal static GGPlayer? FindCandidate(Dictionary<int, GGPlayer>.ValueCollection candidates,
        GGPlayer? previousLeader)
    {
        GGPlayer? leader = null;
        uint leaderLevel = 0;
        foreach (var player in candidates)
        {
            if (!player.LeaderParticipant || player.Level == 0)
                continue;

            if (player.Level > leaderLevel ||
                (player.Level == leaderLevel && ReferenceEquals(leader, previousLeader) &&
                 !ReferenceEquals(player, previousLeader)))
            {
                leader = player;
                leaderLevel = player.Level;
            }
        }

        return leader;
    }

    // Return true only when a full candidate search was necessary.
    internal bool Update(GGPlayer player, uint previousLevel)
    {
        if (ReferenceEquals(Current, player))
        {
            if (!player.LeaderParticipant || player.Level == 0 || player.Level < previousLevel)
            {
                Current = players.FindLeaderCandidate(player);
                return true;
            }

            return false;
        }

        if (player.LeaderParticipant && player.Level > 0 &&
            (Current == null || player.Level > Current.Level))
            Current = player;

        return false;
    }
}
