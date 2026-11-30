using System.Drawing;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes.Registration;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Cvars;
using CounterStrikeSharp.API.Modules.Timers;
using GunGame.Variables;
using CounterStrikeSharp.API.Modules.Utils;
using Microsoft.Extensions.Logging;
using Timer = CounterStrikeSharp.API.Modules.Timers.Timer;
using Vector3 = System.Numerics.Vector3;

namespace GunGame;

public partial class GunGame
{
    private sealed class SpawnProtection(GGPlayer player, CCSPlayerPawn pawn)
    {
        public GGPlayer Player { get; } = player;
        public CHandle<CCSPlayerPawn> Pawn { get; } = new(pawn.EntityHandle.Raw);
        public int OriginalAlpha { get; } = pawn.Render.A;
        public Timer? ExpiryTimer { get; set; }
        public Vector3? Origin { get; set; }
        public bool SettlingAtSpawn { get; set; } = true;

        public bool HasMoved(Vector3 current, bool grounded, int mode, float radius)
        {
            var origin = Origin ?? current;
            if (mode == 2 && SettlingAtSpawn)
            {
                // The spawn position can be above the floor. A jump still counts immediately.
                origin.Z = Math.Min(origin.Z, current.Z);
                SettlingAtSpawn = !grounded;
            }
            Origin = origin;
            var delta = current - origin;
            if (mode == 3)
                delta.Z = 0;
            float limit = mode == 3 ? radius : 0.1f;
            return delta.LengthSquared() > limit * limit;
        }
    }

    private readonly Dictionary<int, SpawnProtection> protectedPlayers = new();
    private Timer? protectionMovementTimer;
    private bool protectionButtonsRegistered;
    private ConVar<float>? respawnImmunity;
    private float serverImmunityTime;
    private int protectionTimeIndex = 3;

    private int? mapProtectionMode;
    private int ProtectionMode => mapProtectionMode ?? Config.SpawnProtectionMode;

    [ConsoleCommand("gg_spawn_immunity_mode", "Set the spawn protection mode for the current map")]
    [CommandHelper(whoCanExecute: CommandUsage.SERVER_ONLY)]
    public void OnSpawnImmunityModeCommand(CCSPlayerController? caller, CommandInfo command)
    {
        if (command.ArgCount != 2 || !int.TryParse(command.GetArg(1), out var mode) || mode is < 0 or > 3)
        {
            command.ReplyToCommand($"Usage: gg_spawn_immunity_mode <0-3>. Current mode: {ProtectionMode}.");
            return;
        }

        mapProtectionMode = mode;
        if (mode == 0)
            DisableSpawnProtection();
        else if (GGVariables.Instance.IsActive)
        {
            EnableSpawnProtection();
            if (respawnImmunity == null)
            {
                command.ReplyToCommand("Spawn protection could not be enabled. Check the server log.");
                return;
            }
            UpdateProtectionMovementTimer();
            if (ProtectionMode is 2 or 3)
                CheckProtectionMovement();
        }

        command.ReplyToCommand($"Spawn protection mode for this map: {mode}.");
    }

    private void ValidateSpawnProtectionConfig()
    {
        if (Config.SpawnProtectionMode is < 0 or > 3)
        {
            Logger.LogWarning("Invalid SpawnProtectionMode. Leaving spawn protection to the server.");
            Config.SpawnProtectionMode = 0;
        }
        if (Config.SpawnProtectionTimeMode is not (1 or 2))
        {
            Logger.LogWarning("Invalid SpawnProtectionTimeMode. Using the player count.");
            Config.SpawnProtectionTimeMode = 1;
        }
        if (Config.SpawnProtectionTimes is not { Length: 4 } ||
            Config.SpawnProtectionTimes.Any(time => !float.IsFinite(time) || time < 0))
        {
            Logger.LogWarning("Invalid SpawnProtectionTimes. Using the default durations.");
            Config.SpawnProtectionTimes = new GGConfig().SpawnProtectionTimes;
        }
        if (!float.IsFinite(Config.SpawnProtectionFixedTime) || Config.SpawnProtectionFixedTime < 0)
            Config.SpawnProtectionFixedTime = new GGConfig().SpawnProtectionFixedTime;
        if (!float.IsFinite(Config.SpawnProtectionRadius) || Config.SpawnProtectionRadius <= 0)
            Config.SpawnProtectionRadius = new GGConfig().SpawnProtectionRadius;
    }

    private void EnableSpawnProtection()
    {
        if (ProtectionMode == 0 || respawnImmunity != null)
            return;

        respawnImmunity = ConVar<float>.Find("mp_respawn_immunitytime");
        if (respawnImmunity == null)
        {
            Logger.LogWarning("Spawn protection is unavailable because mp_respawn_immunitytime was not found.");
            return;
        }

        serverImmunityTime = respawnImmunity.Value;
        if (serverImmunityTime != 0)
            respawnImmunity.Value = 0;
    }

    private void DisableSpawnProtection()
    {
        if (respawnImmunity == null)
            return;

        foreach (var slot in protectedPlayers.Keys.ToArray())
            EndSpawnProtection(slot);
        UpdateProtectionMovementTimer();
        RemoveProtectionButtonsListenerIfIdle();
        if (respawnImmunity.Value == 0 && serverImmunityTime != 0)
            respawnImmunity.Value = serverImmunityTime;
        respawnImmunity = null;
    }

    private HookResult UpdateProtectionTime(EventSwitchTeam teamSwitch, GameEventInfo info)
    {
        if (!Utilities.GetPlayers().Any(player => player.IsValid && player.IsBot && !player.IsHLTV))
            protectionTimeIndex = teamSwitch.Numplayers switch { 3 => 0, 5 => 1, 7 => 2, _ => 3 };
        return HookResult.Continue;
    }

    private void StartSpawnProtection(CCSPlayerController controller, GGPlayer player)
    {
        EndSpawnProtection(player.Slot);
        if (respawnImmunity == null || controller.IsBot || controller.IsHLTV ||
            !TryGetPlayerPawn(controller, out var pawn) || pawn.LifeState != (byte)LifeState_t.LIFE_ALIVE)
            return;

        float duration = ProtectionDuration();
        if (duration <= 0 || (controller.Buttons & PlayerButtons.Attack) != 0)
            return;

        var protection = new SpawnProtection(player, pawn);
        // GG2 owns these timers and stops them on map end and unload.
        protection.ExpiryTimer = new Timer(duration, () =>
        {
            protection.ExpiryTimer = null;
            if (protectedPlayers.TryGetValue(player.Slot, out var current) && ReferenceEquals(current, protection))
                EndSpawnProtection(player.Slot);
        });
        protectedPlayers.Add(player.Slot, protection);
        if (pawn.AbsOrigin is { } origin)
            UpdateProtectionOrigin(player.Slot, pawn, origin);
        pawn.TakesDamage = false;
        SetProtectionAlpha(pawn, 128);
        if (!protectionButtonsRegistered)
        {
            RegisterListener<Listeners.OnPlayerButtonsChanged>(OnProtectionButtonsChanged);
            protectionButtonsRegistered = true;
        }
        UpdateProtectionMovementTimer();
    }

    private static void SetProtectionAlpha(CCSPlayerPawn pawn, int alpha)
    {
        pawn.Render = Color.FromArgb(alpha, pawn.Render);
        Utilities.SetStateChanged(pawn, "CBaseModelEntity", "m_clrRender");
    }

    private bool IsSpawnProtected(int slot, CCSPlayerPawn pawn) =>
        protectedPlayers.TryGetValue(slot, out var state) && state.Pawn.Raw == pawn.EntityHandle.Raw;

    private void UpdateProtectionOrigin(int slot, CCSPlayerPawn pawn, Vector position)
    {
        if (protectedPlayers.TryGetValue(slot, out var state) && state.Pawn.Raw == pawn.EntityHandle.Raw)
        {
            state.Origin = new Vector3(position.X, position.Y, position.Z);
            state.SettlingAtSpawn = true;
        }
    }

    private void EndSpawnProtection(int slot, bool fromButtonListener = false)
    {
        if (!protectedPlayers.Remove(slot, out var state))
            return;

        var expiryTimer = state.ExpiryTimer;
        state.ExpiryTimer = null;
        expiryTimer?.Kill();

        if (state.Pawn.Value is { IsValid: true } pawn)
        {
            SetProtectionAlpha(pawn, state.OriginalAlpha);
            pawn.TakesDamage = !state.Player.TripleGodModeApplied;
        }
        UpdateProtectionMovementTimer();
        if (fromButtonListener && protectedPlayers.Count == 0)
            Server.NextFrame(RemoveProtectionButtonsListenerIfIdle);
        else
            RemoveProtectionButtonsListenerIfIdle();
    }

    private void RemoveProtectionButtonsListenerIfIdle()
    {
        if (!protectionButtonsRegistered || protectedPlayers.Count != 0)
            return;

        protectionButtonsRegistered = false;
        RemoveListener<Listeners.OnPlayerButtonsChanged>(OnProtectionButtonsChanged);
    }

    private void OnProtectionButtonsChanged(CCSPlayerController controller, PlayerButtons pressed, PlayerButtons released)
    {
        if ((pressed & PlayerButtons.Attack) != 0 && protectedPlayers.TryGetValue(controller.Slot, out var state)
            && controller.PlayerPawn.Raw == state.Pawn.Raw)
            EndSpawnProtection(controller.Slot, fromButtonListener: true);
    }

    private float ProtectionDuration() => Config.SpawnProtectionTimeMode == 2
        ? Config.SpawnProtectionFixedTime : Config.SpawnProtectionTimes[protectionTimeIndex];

    private void UpdateProtectionMovementTimer()
    {
        if (protectedPlayers.Count != 0 && ProtectionMode is 2 or 3)
        {
            protectionMovementTimer ??= new Timer(0.1f, CheckProtectionMovement, TimerFlags.REPEAT);
            return;
        }

        var timer = protectionMovementTimer;
        protectionMovementTimer = null;
        timer?.Kill();
    }

    private void CheckProtectionMovement()
    {
        foreach (var (slot, state) in protectedPlayers)
        {
            var pawn = state.Pawn.Value;
            if (pawn == null || !pawn.IsValid ||
                pawn.LifeState != (byte)LifeState_t.LIFE_ALIVE)
            {
                EndSpawnProtection(slot);
                continue;
            }
            if (pawn.AbsOrigin is not { } position)
                continue;

            var current = new Vector3(position.X, position.Y, position.Z);
            bool grounded = (pawn.Flags & (uint)PlayerFlags.FL_ONGROUND) != 0;
            if (state.HasMoved(current, grounded, ProtectionMode, Config.SpawnProtectionRadius))
                EndSpawnProtection(slot);
        }
    }
}
