using System.Globalization;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Extensions;
using CounterStrikeSharp.API.Modules.Timers;
using GunGame.Stats;
using GunGame.Variables;
using Microsoft.Extensions.Logging;
using GameTimer = CounterStrikeSharp.API.Modules.Timers.Timer;

namespace GunGame;

public partial class GunGame
{
    private const string PanoramaLayoutPath = "panorama/layout/custom_game/gungame.vxml_c";
    internal const int PanoramaTopLimit = 20;
    private static readonly string[] PanoramaPanels =
        ["gg_warmup", "gg_progress", "gg_leader", "gg_feed", "gg_warning", "gg_result", "gg_top", "gg_reply"];

    private sealed class PanoramaPlayer(long connectionId)
    {
        public long ConnectionId { get; } = connectionId;
        public Dictionary<string, GameTimer> Timers { get; } = new();
        public Dictionary<string, string> Texts { get; } = new();
        public HashSet<string> Visible { get; } = new();
        public Queue<string> Feed { get; } = new(3);
        public int Step { get; set; }
        public int ZeusKills { get; set; }
        public int ExtraKills { get; set; }
    }

    private readonly Dictionary<int, PanoramaPlayer> panoramaPlayers = new();
    private readonly Dictionary<int, long> panoramaTopRequests = new();
    private long panoramaTopRequestId;
    private CCSCustomHudLayout? panoramaLayout;
    private bool panoramaLayoutFailed;
    private bool panoramaUpdateWarningLogged;

    private CCSCustomHudLayout? GetPanoramaLayout()
    {
        if (panoramaLayout is { IsValid: true })
            return panoramaLayout;
        if (panoramaLayoutFailed)
            return null;

        if (panoramaLayout != null)
        {
            foreach (int slot in panoramaPlayers.Keys.ToArray())
                ClearPanoramaPlayer(slot, null);
        }

        try
        {
            panoramaLayout = Utilities.CreateEntityByName<CCSCustomHudLayout>("custom_hud_layout");
            if (panoramaLayout == null || panoramaLayout.Handle == IntPtr.Zero)
                throw new InvalidOperationException("Cannot create custom_hud_layout.");

            panoramaLayout.StrLayout = PanoramaLayoutPath;
            panoramaLayout.DispatchSpawn();
            if (panoramaLayout.IsValid)
                return panoramaLayout;

            throw new InvalidOperationException("Cannot spawn the GunGame HUD.");
        }
        catch (Exception ex)
        {
            RemovePanoramaLayout();
            panoramaLayoutFailed = true;
            Logger.LogWarning(ex, "GunGame Panorama is unavailable for this map. Using standard notifications.");
            return null;
        }
    }

    private bool TryUsePanorama(CCSPlayerController player, Action<CCSCustomHudLayout, PanoramaPlayer> update)
    {
        if (!Config.UsePanoramaNotifications || !IsValidHuman(player))
            return false;

        var current = playerManager.FindBySlot(player.Slot);
        if (current == null)
            return false;

        try
        {
            var layout = GetPanoramaLayout();
            if (layout == null)
                return false;

            if (!panoramaPlayers.TryGetValue(player.Slot, out var state) || state.ConnectionId != current.ConnectionId)
            {
                ClearPanoramaPlayer(player.Slot, player);
                state = new PanoramaPlayer(current.ConnectionId);
                panoramaPlayers[player.Slot] = state;
                for (int step = 0; step <= 20; step++)
                    layout.SetHasClassForPlayer(player, "gg_progress_fill", $"gg-step-{step}", step == 0);
            }

            update(layout, state);
            return true;
        }
        catch (Exception ex)
        {
            if (!panoramaUpdateWarningLogged)
            {
                panoramaUpdateWarningLogged = true;
                Logger.LogWarning(ex, "Could not update the GunGame Panorama HUD. Using standard notifications.");
            }
            ClearPanoramaPlayer(player.Slot, player);
            return false;
        }
    }

    private void SetPanoramaText(CCSCustomHudLayout layout, CCSPlayerController player, string field, string text)
    {
        var texts = panoramaPlayers[player.Slot].Texts;
        if (texts.TryGetValue(field, out string? previous) && previous == text)
            return;

        layout.SetDialogVariableStringForPlayer(player, field, field, text);
        layout.SetHasClassForPlayer(player, field, "gg-empty", text.Length == 0);
        texts[field] = text;
    }

    private static void SetPanoramaVisibility(CCSCustomHudLayout layout, CCSPlayerController player, string panel, bool visible)
    {
        layout.SetHasClassForPlayer(player, panel, "gg-hidden", !visible);
        layout.SetHasClassForPlayer(player, panel, "gg-show", visible);
    }

    private void ShowPanoramaPanel(CCSCustomHudLayout layout, CCSPlayerController player, PanoramaPlayer state,
        string panel, float seconds = 0)
    {
        if (state.Timers.Remove(panel, out var previous))
            StopTimer(ref previous);

        if (!state.Visible.Contains(panel))
        {
            SetPanoramaVisibility(layout, player, panel, true);
            state.Visible.Add(panel);
        }

        if (seconds <= 0)
            return;

        int slot = player.Slot;
        int generation = mapGeneration;
        state.Timers[panel] = AddTimer(seconds, () =>
        {
            state.Timers.Remove(panel);
            if (generation != mapGeneration || !panoramaPlayers.TryGetValue(slot, out var current) ||
                current != state || !playerManager.TryGetCurrentPlayer(slot, state.ConnectionId, out _))
                return;

            var recipient = Utilities.GetPlayerFromSlot(slot);
            if (recipient != null)
                HidePanoramaPanel(recipient, panel);
        }, TimerFlags.STOP_ON_MAPCHANGE);
    }

    private void HidePanoramaPanel(CCSPlayerController player, string panel)
    {
        if (!panoramaPlayers.TryGetValue(player.Slot, out var state))
            return;
        if (state.Timers.Remove(panel, out var timer))
            StopTimer(ref timer);
        if (!state.Visible.Remove(panel))
            return;
        if (panel == "gg_feed")
            state.Feed.Clear();

        SetPanoramaHidden(player, panel);
    }

    private void SetPanoramaHidden(CCSPlayerController player, string panel)
    {
        try
        {
            if (player.IsValid && panoramaLayout is { IsValid: true } layout)
                SetPanoramaVisibility(layout, player, panel, false);
        }
        catch (Exception ex)
        {
            if (!panoramaUpdateWarningLogged)
            {
                panoramaUpdateWarningLogged = true;
                Logger.LogWarning(ex, "Could not hide a GunGame Panorama panel.");
            }
        }
    }

    private void ClearPanoramaPlayer(int slot, CCSPlayerController? player)
    {
        if (panoramaPlayers.Remove(slot, out var state))
        {
            foreach (var timer in state.Timers.Values)
            {
                GameTimer? pending = timer;
                StopTimer(ref pending);
            }
        }

        if (player is { IsValid: true } && panoramaLayout is { IsValid: true })
        {
            foreach (string panel in PanoramaPanels)
                SetPanoramaHidden(player, panel);
        }
    }

    private void RemovePanoramaLayout()
    {
        try
        {
            if (panoramaLayout is { IsValid: true })
                panoramaLayout.Remove();
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Could not remove the GunGame Panorama HUD.");
        }
        finally
        {
            panoramaLayout = null;
        }
    }

    private void ResetPanorama()
    {
        foreach (int slot in panoramaPlayers.Keys.ToArray())
            ClearPanoramaPlayer(slot, null);

        panoramaTopRequests.Clear();
        RemovePanoramaLayout();
        panoramaLayoutFailed = false;
        panoramaUpdateWarningLogged = false;
    }

    private bool TryPanoramaWarmup(CCSPlayerController player, GGPlayer? current, int seconds) =>
        TryUsePanorama(player, (layout, state) =>
        {
            HidePanoramaPanel(player, "gg_leader");
            HidePanoramaPanel(player, "gg_progress");
            SetPanoramaText(layout, player, "gg_warmup_label", current?.Translate("panorama.warmup") ?? Localizer["panorama.warmup"]);
            SetPanoramaText(layout, player, "gg_warmup_time", PanoramaTime(seconds));
            ShowPanoramaPanel(layout, player, state, "gg_warmup");
        });

    private static string PanoramaTime(int seconds) =>
        string.Create(CultureInfo.InvariantCulture, $"{seconds / 60}:{seconds % 60:00}");

    private static string PanoramaLevelWord(GGPlayer player, int count)
    {
        if (player.Culture?.TwoLetterISOLanguageName != "ru")
            return player.Translate(count == 1 ? "panorama.word.level.one" : "panorama.word.level.many");

        var suffix = count % 100 is >= 11 and <= 14 ? "many" : (count % 10) switch
        {
            1 => "one",
            >= 2 and <= 4 => "few",
            _ => "many"
        };
        return player.Translate($"panorama.word.level.{suffix}");
    }

    private void RefreshVisibleLeaderProgress()
    {
        if (!Config.UsePanoramaNotifications || !Config.ShowLeaderInHintBox)
            return;

        foreach (var recipient in GetValidPlayers())
        {
            if (panoramaPlayers.TryGetValue(recipient.Slot, out var state) && state.Visible.Contains("gg_progress") &&
                playerManager.FindExistingPlayer(recipient.Slot) is { } current)
                TryPanoramaProgress(recipient, current);
        }
    }

    private bool TryRefreshPlayerProgress(GGPlayer player, bool leaderChanged)
    {
        if (!Config.UsePanoramaNotifications || !player.LeaderParticipant || player.IsBot)
            return false;

        var recipient = Utilities.GetPlayerFromSlot(player.Slot);
        if (recipient == null || !IsValidHuman(recipient))
            return false;

        if (leaderChanged && Config.ShowLeaderInHintBox &&
            panoramaPlayers.TryGetValue(player.Slot, out var state) &&
            state.Visible.Contains("gg_progress") && state.ConnectionId == player.ConnectionId)
            return true;

        return TryPanoramaProgress(recipient, player);
    }

    private bool TryPanoramaProgress(CCSPlayerController recipient, GGPlayer player)
    {
        int total = GGVariables.Instance.WeaponOrderCount;
        if (!Config.UsePanoramaNotifications || total <= 0 || player.Level == 0 ||
            warmupInitialized || GGVariables.Instance.GameWinner != null || recipient.TeamNum is not (2 or 3))
            return false;

        int level = (int)player.Level;
        int kills = GetCustomKillPerLevel(level);
        var leader = Config.ShowLeaderInHintBox ? CurrentLeader : null;
        string leaderName = leader?.PlayerName ?? "";
        string leaderLabel = leader == null ? "" : ReferenceEquals(player, leader)
            ? player.Translate("panorama.lead.self")
            : player.Level == leader.Level ? player.Translate("panorama.lead.tie")
            : player.Translate("panorama.lead.label");
        string leaderLevel = leader == null ? "" : ((int)leader.Level).ToString(CultureInfo.InvariantCulture);
        if (leader != null && player.Level < leader.Level)
            leaderLevel += $" (-{leader.Level - player.Level})";
        if (ReferenceEquals(player, leader))
            leaderName = "";
        bool showFrags = Config.MultiKillChat && kills > 1;

        return TryUsePanorama(recipient, (layout, state) =>
        {
            HidePanoramaPanel(recipient, "gg_warmup");
            SetPanoramaText(layout, recipient, "gg_progress_level", level.ToString(CultureInfo.InvariantCulture));
            SetPanoramaText(layout, recipient, "gg_progress_total", $"/{total}");
            layout.SetHasClassForPlayer(recipient, "gg_progress_shield", "gg-empty", !showFrags);
            SetPanoramaText(layout, recipient, "gg_progress_frags",
                showFrags ? $"{Math.Clamp(player.CurrentKillsPerWeap, 0, kills)}/{kills}" : "");
            SetPanoramaText(layout, recipient, "gg_progress_lead_label", leaderLabel);
            SetPanoramaText(layout, recipient, "gg_progress_lead_name", leaderName);
            SetPanoramaText(layout, recipient, "gg_progress_lead_level", leaderLevel);
            SetPanoramaText(layout, recipient, "gg_progress_zeus",
                state.ZeusKills > 0 ? player.Translate("panorama.zeus", state.ZeusKills) : "");
            SetPanoramaText(layout, recipient, "gg_progress_extra",
                state.ExtraKills > 0 && state.ZeusKills == 0 ? player.Translate("panorama.extra", state.ExtraKills) : "");
            int step = Math.Clamp((int)Math.Round(level * 20.0 / total), 0, 20);
            if (step != state.Step)
            {
                layout.SetHasClassForPlayer(recipient, "gg_progress_fill", $"gg-step-{state.Step}", false);
                layout.SetHasClassForPlayer(recipient, "gg_progress_fill", $"gg-step-{step}", true);
                state.Step = step;
            }
            ShowPanoramaPanel(layout, recipient, state, "gg_progress");
        });
    }

    internal bool TryUpdatePanoramaLeaderRequirements(int slot, ulong steamId, int zeusKillsRemaining, int extraKillsRemaining)
    {
        if (!Config.UsePanoramaNotifications || Utilities.GetPlayerFromSlot(slot) is not { } player ||
            !IsValidHuman(player) || player.SteamID != steamId || playerManager.FindBySlot(slot) is not { } current)
            return false;

        if (!TryUsePanorama(player, (_, state) =>
            {
                state.ZeusKills = zeusKillsRemaining;
                state.ExtraKills = extraKillsRemaining;
            }))
            return false;

        // Clearing a requirement should not open a new panel after the match.
        return TryPanoramaProgress(player, current) || (zeusKillsRemaining == 0 && extraKillsRemaining == 0);
    }

    internal bool TryShowPanoramaKnifeStealLimit(int slot, ulong steamId) =>
        Config.UsePanoramaNotifications && Utilities.GetPlayerFromSlot(slot) is { } player &&
        IsValidHuman(player) && player.SteamID == steamId && playerManager.FindBySlot(slot) is { } current &&
        TryPanoramaNotice(player, current.Translate("panorama.knife.limit"));

    private bool TryPanoramaNotice(CCSPlayerController player, string text, bool information = false) =>
        TryUsePanorama(player, (layout, state) =>
        {
            HidePanoramaPanel(player, "gg_reply");
            SetPanoramaText(layout, player, "gg_warning_text", text);
            layout.SetHasClassForPlayer(player, "gg_warning", "gg-info", information);
            ShowPanoramaPanel(layout, player, state, "gg_warning", 4);
        });

    internal bool TryPanoramaReply(CCSPlayerController player, string text, string detail = "")
    {
        bool shown = false;
        return TryUsePanorama(player, (layout, state) =>
        {
            if (state.Visible.Contains("gg_warning"))
                return;
            SetPanoramaText(layout, player, "gg_reply_text", text);
            SetPanoramaText(layout, player, "gg_reply_detail", detail);
            ShowPanoramaPanel(layout, player, state, "gg_reply", 4);
            shown = true;
        }) && shown;
    }

    private bool TryPanoramaLeader(CCSPlayerController player, string text) =>
        TryUsePanorama(player, (layout, state) =>
        {
            HidePanoramaPanel(player, "gg_warmup");
            SetPanoramaText(layout, player, "gg_leader_text", text);
            ShowPanoramaPanel(layout, player, state, "gg_leader", 3);
        });

    private bool TryPanoramaFeed(CCSPlayerController player, string text) =>
        TryUsePanorama(player, (layout, state) =>
        {
            if (state.Feed.Count == 3)
                state.Feed.Dequeue();
            state.Feed.Enqueue(text);
            var recent = state.Feed.Reverse().ToArray();
            for (int i = 0; i < 3; i++)
            {
                SetPanoramaText(layout, player, $"gg_feed_text_{i}", i < recent.Length ? recent[i] : "");
                layout.SetHasClassForPlayer(player, $"gg_feed_row_{i}", "gg-empty", i >= recent.Length);
            }
            ShowPanoramaPanel(layout, player, state, "gg_feed", 5);
        });

    private void HidePanoramaMatch(CCSPlayerController player)
    {
        foreach (string panel in PanoramaPanels)
        {
            if (panel != "gg_result")
                HidePanoramaPanel(player, panel);
        }
    }

    private bool TryPanoramaResult(CCSPlayerController player, GGPlayer current, string winner, string victim) =>
        TryUsePanorama(player, (layout, state) =>
        {
            HidePanoramaMatch(player);
            SetPanoramaText(layout, player, "gg_result_label", current.Translate("panorama.winner"));
            SetPanoramaText(layout, player, "gg_result_winner", winner);
            SetPanoramaText(layout, player, "gg_result_target",
                victim.Length > 0 ? current.Translate("panorama.final.kill", victim) : "");
            ShowPanoramaPanel(layout, player, state, "gg_result");
        });

    private bool IsPanoramaResultVisible(CCSPlayerController player, GGPlayer current) =>
        Config.UsePanoramaNotifications && panoramaLayout is { IsValid: true } &&
        panoramaPlayers.TryGetValue(player.Slot, out var currentState) &&
        currentState.ConnectionId == current.ConnectionId && currentState.Visible.Contains("gg_result");

    private void ShowWinnerHtmlFallback(CCSPlayerController player, GGPlayer current, string winner, string victim, int team)
    {
        string colour = team == 2 ? "#FF5959" : team == 3 ? "#00BFFF" : "#FFFFFF";
        string title = current.Translate("winner.is", System.Net.WebUtility.HtmlEncode(winner));
        string details = victim.Length == 0 ? "" : "<br>" + current.Translate("looser.is", System.Net.WebUtility.HtmlEncode(victim));
        int seconds = Math.Max(5, (int)Math.Ceiling(Config.EndGameDelay - 5));
        player.PrintToCenterHtml($"<font color='{colour}'>{title}{details}</font>", seconds);
    }

    private bool TryPanoramaTop(CCSPlayerController player, GGPlayer current, IReadOnlyList<GunGameTopEntry>? entries) =>
        TryUsePanorama(player, (layout, state) =>
        {
            int count = Math.Min(entries?.Count ?? 0, PanoramaTopLimit);
            SetPanoramaText(layout, player, "gg_top_title", current.Translate("panorama.top.title"));
            SetPanoramaText(layout, player, "gg_top_status", entries == null ? current.Translate("panorama.stats.error") :
                count == 0 ? current.Translate("panorama.top.empty") : "");
            for (int column = 0; column < 2; column++)
            {
                bool empty = count <= column * 10;
                layout.SetHasClassForPlayer(player, $"gg_top_column_{column}", "gg-empty", empty);
                SetPanoramaText(layout, player, $"gg_top_player_label_{column}", current.Translate("panorama.top.player"));
                SetPanoramaText(layout, player, $"gg_top_wins_label_{column}", current.Translate("panorama.top.wins"));
            }
            for (int i = 0; i < PanoramaTopLimit; i++)
            {
                bool occupied = i < count;
                layout.SetHasClassForPlayer(player, $"gg_top_row_{i}", "gg-empty", !occupied);
                if (occupied)
                {
                    var entry = entries![i];
                    SetPanoramaText(layout, player, $"gg_top_place_{i}", (i + 1).ToString(CultureInfo.InvariantCulture));
                    SetPanoramaText(layout, player, $"gg_top_player_{i}", entry.Name);
                    SetPanoramaText(layout, player, $"gg_top_wins_{i}", entry.Wins.ToString(CultureInfo.InvariantCulture));
                }
            }
            ShowPanoramaPanel(layout, player, state, "gg_top", 12);
        });
}
