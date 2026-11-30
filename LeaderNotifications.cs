using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Entities.Constants;
using GunGame.Variables;
using Microsoft.Extensions.Logging;

namespace GunGame;

public partial class GunGame
{
    private readonly LeaderTracker leaderTracker;
    private bool leaderTrackingSuspended;
    private int leaderEventDepth;
    private LeaderState leaderEventStart;
    // Reuse the buffer for notifications; a knife steal changes two players.
    private readonly List<(GGPlayer Player, int OldLevel)> leaderEventPlayers = new(2);

    private readonly record struct LeaderState(GGPlayer? Player, uint Level);

    private bool LeaderTrackingActive => GGVariables.Instance.IsActive &&
        GGVariables.Instance.WarmupFinished && !warmupInitialized &&
        !leaderTrackingSuspended &&
        !(Config.WarmupEnabled && GGVariables.Instance.FirstRound);

    internal GGPlayer? CurrentLeader => LeaderTrackingActive ? leaderTracker.Current : null;

    private LeaderState CaptureLeader() => new(leaderTracker.Current, leaderTracker.Current?.Level ?? 0);

    private void InitialiseLeader()
    {
        if (!LeaderTrackingActive)
            return;

        leaderTracker.Initialise();
        LogLeaderChange(default, "initialise", true);
        RefreshVisibleLeaderProgress();
    }

    internal void UpdateLeaderParticipation(GGPlayer player, CCSPlayerController controller, int team)
    {
        // An ordinary respawn does not change participation.
        if (player.TeamNum == team && player.LeaderParticipant)
            return;

        player.TeamNum = team;
        bool participating = player.IsInActiveTeam && controller.IsValid &&
            controller.Connected == PlayerConnectedState.Connected && !controller.IsHLTV;
        SetLeaderParticipation(player, participating);
    }

    private void RemoveLeaderParticipant(GGPlayer player) => SetLeaderParticipation(player, false);

    private void SetLeaderParticipation(GGPlayer player, bool participating)
    {
        if (player.LeaderParticipant == participating)
            return;

        var before = CaptureLeader();
        player.LeaderParticipant = participating;
        if (!LeaderTrackingActive)
            return;

        bool searched = leaderTracker.Update(player, player.Level);
        LogLeaderChange(before, participating ? "join active team" : "leave active team", searched);
        if (leaderEventDepth == 0)
            PublishLeaderChange(before, !participating);
    }

    internal void OnTrackedLevelChanged(GGPlayer player, uint previousLevel)
    {
        if (!LeaderTrackingActive || !player.LeaderParticipant)
            return;

        var before = CaptureLeader();
        if (ReferenceEquals(before.Player, player))
            before = new(player, previousLevel);

        bool searched = leaderTracker.Update(player, previousLevel);
        LogLeaderChange(before, "level change", searched);
        if (leaderEventDepth == 0)
            PublishLeaderChange(before, false);
    }

    private void LogLeaderChange(LeaderState before, string reason, bool searched)
    {
        if (!Config.LeaderDebug)
            return;

        var after = CaptureLeader();
        if (!searched && before == after)
            return;

        Logger.LogInformation(
            "[GunGame] Leader: reason={Reason}, previous={Previous} ({PreviousLevel}), current={Current} ({CurrentLevel}), fullSearch={FullSearch}",
            reason, before.Player?.PlayerName ?? "none", before.Level,
            after.Player?.PlayerName ?? "none", after.Level, searched);
    }

    private void BeginLeaderEvent()
    {
        if (leaderEventDepth++ != 0)
            return;

        leaderEventStart = CaptureLeader();
        leaderEventPlayers.Clear();
    }

    private void RecordLeaderEventLevelChange(GGPlayer player, int oldLevel)
    {
        for (int i = 0; i < leaderEventPlayers.Count; i++)
        {
            if (ReferenceEquals(leaderEventPlayers[i].Player, player))
                return;
        }

        leaderEventPlayers.Add((player, oldLevel));
    }

    private void EndLeaderEvent()
    {
        if (--leaderEventDepth != 0)
            return;

        if (!LeaderTrackingActive || GGVariables.Instance.GameWinner != null)
        {
            leaderEventPlayers.Clear();
            leaderEventStart = default;
            return;
        }

        var before = leaderEventStart;
        var after = CaptureLeader();
        bool leaderChanged = PublishLeaderChange(before, true);
        bool leaderAnnounced = after.Player != null &&
            (after.Player != before.Player || after.Level > before.Level);

        foreach (var entry in leaderEventPlayers)
        {
            var player = entry.Player;
            if (!player.LeaderParticipant || player.Level == entry.OldLevel)
                continue;

            bool panoramaShown = TryRefreshPlayerProgress(player, leaderChanged);
            if ((!panoramaShown || !Config.ShowLeaderInHintBox) && !player.IsBot &&
                (!ReferenceEquals(player, after.Player) || !leaderAnnounced))
            {
                var recipient = Utilities.GetPlayerFromSlot(player.Slot);
                if (recipient != null && IsValidHuman(recipient))
                    PrintLeaderPosition(recipient, player);
            }

            if (!leaderChanged && after.Player != null && !ReferenceEquals(player, after.Player) &&
                player.Level == after.Level && entry.OldLevel < player.Level)
                AnnounceLeaderTie(player);
        }

        leaderEventPlayers.Clear();
        leaderEventStart = default;
    }

    // Compare the final state with the state before the event. Do not publish intermediate knife steals.
    private bool PublishLeaderChange(LeaderState before, bool announce)
    {
        var after = CaptureLeader();
        if (before == after)
            return false;

        if (GGVariables.Instance.GameWinner != null)
            return true;

        RefreshVisibleLeaderProgress();
        if (!announce || after.Player == null)
            return true;

        if (after.Player != before.Player || after.Level > before.Level)
        {
            AnnounceLeader(after.Player);
            PlaySoundForLeaderLevel(after.Player.Slot);
        }

        return true;
    }

    private void PrintLeaderPosition(CCSPlayerController recipient, GGPlayer player)
    {
        var leader = CurrentLeader;
        if (leader == null || !player.LeaderParticipant)
            return;

        if (ReferenceEquals(player, leader))
            recipient.PrintToChat(player.Translate("you.leader"));
        else if (player.Level == leader.Level)
            recipient.PrintToChat(player.Translate("onleader.level"));
        else if (player.Level < leader.Level)
            recipient.PrintToChat(player.Translate("levels.behind", leader.Level - player.Level));
    }

    private void AnnounceLeader(GGPlayer leader)
    {
        var weapon = leader.LevelWeapon;
        bool showWeapon = Config.ShowLeaderWeapon && weapon.Index > 0;
        foreach (var recipient in GetValidPlayers())
        {
            var player = playerManager.FindExistingPlayer(recipient.Slot);
            if (player == null)
                continue;

            if (showWeapon)
            {
                if (!TryPanoramaLeader(recipient, player.Translate("panorama.leader.weapon", leader.PlayerName, weapon.Name)))
                    recipient.PrintToCenter(player.Translate("leading.onweapon", leader.PlayerName, weapon.Name));
            }
            else if (!TryPanoramaLeader(recipient, player.Translate("panorama.leader.level", leader.PlayerName, leader.Level)))
                recipient.PrintToCenter(player.Translate("leading.onlevel", leader.PlayerName, leader.Level));
        }
    }

    private void AnnounceLeaderTie(GGPlayer player)
    {
        foreach (var recipient in GetValidPlayers())
        {
            var current = playerManager.FindExistingPlayer(recipient.Slot);
            if (current == null)
                continue;

            if (!TryPanoramaLeader(recipient, current.Translate("panorama.leader.tie", player.PlayerName, player.Level)))
                recipient.PrintToCenter(current.Translate("tiedwith.leader", player.PlayerName, player.Level));
        }
    }
}
