# Leader tracking

The leader is the first active participant to reach the highest current level.
An equal level does not replace the leader. If the leader loses a level, prefer
another player already at that level. When the leader leaves, select the first
eligible candidate at the highest level. Bots count; spectators and HLTV do not.

Normal updates and reads are constant-time. Search the existing player collection
only when initialising the match, when the leader loses a level, or when the
leader leaves the active match. Warm-up is excluded. A knife steal updates both
levels before publishing the final leader notification.

Enable `"LeaderDebug": true` in `gungame.json` temporarily. Search for
`[GunGame] Leader:` in the server log. The `fullSearch` field identifies
a full candidate search. Disable diagnostics after testing.

## Algorithm tests

From the repository root:

```sh
dotnet run --project tests/LeaderTracker.Tests/LeaderTracker.Tests.csproj
```

The test executable compiles the production tracker and candidate selection
with minimal stand-ins for the game types. No extra NuGet packages are required.
These tests do not validate CounterStrikeSharp event ordering, native HUD updates
or server performance. Validate those behaviours on a running server.
