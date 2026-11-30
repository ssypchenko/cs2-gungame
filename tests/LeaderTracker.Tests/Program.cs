using GunGame;

var players = new PlayerManager();
var tracker = new LeaderTracker(players);
int checks = 0;

void Expect(GGPlayer? expected, int searches, string scenario)
{
    if (!ReferenceEquals(tracker.Current, expected) || players.Searches != searches)
        throw new InvalidOperationException(
            $"{scenario}: expected {expected?.PlayerName ?? "none"}, searches={searches}; " +
            $"actual {tracker.Current?.PlayerName ?? "none"}, searches={players.Searches}");
    checks++;
}

void Level(GGPlayer player, uint level)
{
    uint previous = player.Level;
    player.Level = level;
    tracker.Update(player, previous);
}

void Participate(GGPlayer player, bool participating)
{
    if (player.LeaderParticipant == participating)
        return;

    player.LeaderParticipant = participating;
    tracker.Update(player, player.Level);
}

tracker.Initialise();
Expect(null, 1, "Empty match");

var a = new GGPlayer("A", 5);
var b = new GGPlayer("B", 4);
var c = new GGPlayer("C", 4);
var spectator = new GGPlayer("Spectator", 30, false);
var zero = new GGPlayer("Zero", 0);
players.Players.Add(1, a);
players.Players.Add(2, b);
players.Players.Add(3, c);
players.Players.Add(4, spectator);
players.Players.Add(5, zero);

tracker.Update(a, a.Level);
Expect(a, 1, "First active player");
tracker.Update(spectator, spectator.Level);
tracker.Update(zero, zero.Level);
Expect(a, 1, "Excluded participants");
Level(a, 8);
Expect(a, 1, "Leader advances");
Level(b, 5);
Expect(a, 1, "Trailing player advances");
Level(b, 8);
Expect(a, 1, "Equal level retains leader");
Level(b, 9);
Expect(b, 1, "Strictly higher level takes lead");
Level(c, 8);
Expect(b, 1, "Second trailing player");
Level(b, 8);
Expect(a, 2, "Leader falls to an already occupied level");
Level(a, 10);
Expect(a, 2, "Leader advances again");
Level(a, 9);
Expect(a, 3, "Leader falls but remains ahead");
Level(c, 7);
Expect(a, 3, "Trailing player loses level");
Participate(a, false);
Expect(b, 4, "Leader moves to spectators");
Participate(a, false);
Expect(b, 4, "Repeated departure does not search");
Participate(a, true);
Expect(a, 4, "Returning player overtakes leader");
Level(c, 8);
Participate(a, false);
Expect(b, 5, "First candidate at highest level");
players.Players.Remove(1);
var replacement = new GGPlayer("Replacement", 8);
players.Players.Add(1, replacement);
tracker.Update(replacement, replacement.Level);
Expect(b, 5, "Reused slot does not inherit leadership");
Level(replacement, 7);
Expect(b, 5, "Trailing player loses level after slot reuse");
Participate(b, false);
Expect(c, 6, "Leader disconnects");
Participate(b, false);
Expect(c, 6, "Repeated disconnect does not search");
Participate(c, false);
Expect(replacement, 7, "Remaining eligible player");
Participate(replacement, false);
Expect(null, 8, "No eligible players remain");
Level(spectator, 35);
Expect(null, 8, "Spectator changes level");
Participate(spectator, true);
Expect(spectator, 8, "Spectator joins the active match");
tracker.Reset();
Expect(null, 8, "Match resets");
tracker.Initialise();
Expect(spectator, 9, "Match initialisation");

Console.WriteLine($"Passed {checks} leader tracker checks.");
