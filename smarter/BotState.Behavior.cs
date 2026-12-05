using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Utils;

namespace BotState;

public partial class BotState
{

    // Resets the Bot's look-around bookkeeping so it can reacquire threats
    private static void ResetLookAroundForBot(CCSPlayerController? player)
    {
        if (player == null || !player.IsValid || !player.IsBot) return;
        var pawn = player.PlayerPawn?.Value;
        if (pawn == null || !pawn.IsValid) return;
        var bot = pawn.Bot;
        if (bot == null) return;

        ref float inhibitLookAroundTimestamp = ref bot.InhibitLookAroundTimestamp;
        inhibitLookAroundTimestamp = 0f;

        ref int checkedHidingSpotCount = ref bot.CheckedHidingSpotCount;
        checkedHidingSpotCount = 0;

        ref float lookAroundStateTimestamp = ref bot.LookAroundStateTimestamp;
        lookAroundStateTimestamp = 0f;
    }
    //---------------------------------------------------------------------------------------
    // Removes the native early-round safe period for this Bot.
    private static void ApplyBotState(CCSPlayerController player)
    {
        var pawn = player.PlayerPawn.Value;
        if (pawn == null || !pawn.IsValid) return;

        var bot = pawn.Bot;
        if (bot == null) return;

        ref float safeTime = ref bot.SafeTime;
        safeTime = 0f;

        ref bool hasVisitedEnemySpawn = ref bot.HasVisitedEnemySpawn;
        hasVisitedEnemySpawn = true;
    }

    private static void UpdateBotBehavior(CCSBot bot, float now, bool allowDodge, ArenaCombatSettings combatSettings)
    {
        ref bool isSleeping = ref bot.IsSleeping;
        isSleeping = false;

        ref bool allowActive = ref bot.AllowActive;
        allowActive = true;

        // Only the full upstream tier overrides the profile's firing cooldown.
        if (combatSettings.OverrideFireTiming)
        {
            bot.IsRapidFiring = true;
            bot.FireWeaponTimestamp = 0f;
        }

        ref float peripheralTimestamp = ref bot.PeripheralTimestamp;
        peripheralTimestamp = 0.0f;

        // Alert
        CountdownTimer alertTimer = bot.AlertTimer;
        ref float alertduration = ref alertTimer.Duration;
        alertduration = 600.0f;

        ref float alerttimestamp = ref alertTimer.Timestamp;
        alerttimestamp = now + alertduration;

        ref float alerttimescale = ref alertTimer.Timescale;
        alerttimescale = 1.0f;
        // Never ignore enemies
        CountdownTimer ignoreEnemiesTimer = bot.IgnoreEnemiesTimer;

        ref float ignoreEnemiesduration = ref ignoreEnemiesTimer.Duration;
        ignoreEnemiesduration = 0.0f;

        ref float ignoreEnemiestimestamp = ref ignoreEnemiesTimer.Timestamp;
        ignoreEnemiestimestamp = 0.0f;

        ref float ignoreEnemiestimescale = ref ignoreEnemiesTimer.Timescale;
        ignoreEnemiestimescale = 1.0f;

        if (combatSettings.ClearPanic)
        {
            CountdownTimer panicTimer = bot.PanicTimer;

            ref float panicduration = ref panicTimer.Duration;
            panicduration = 0.0f;

            ref float panictimestamp = ref panicTimer.Timestamp;
            panictimestamp = 0.0f;

            ref float panictimescale = ref panicTimer.Timescale;
            panictimescale = 1.0f;
        }
        if (combatSettings.ClearSurprise)
        {
            CountdownTimer surpriseTimer = bot.SurpriseTimer;

            ref float surpriseDuration = ref surpriseTimer.Duration;
            surpriseDuration = 0.0f;

            ref float surpriseTimestamp = ref surpriseTimer.Timestamp;
            surpriseTimestamp = 0.0f;

            ref float surpriseTimescale = ref surpriseTimer.Timescale;
            surpriseTimescale = 1.0f;
        }
        // Knife pursuit should not inherit the firearm dodge stimulus.
        ref bool isEnemySniperVisible = ref bot.IsEnemySniperVisible;
        isEnemySniperVisible = allowDodge;

        CountdownTimer sawEnemySniperTimer = bot.SawEnemySniperTimer;

        ref float sawEnemySniperduration = ref sawEnemySniperTimer.Duration;
        sawEnemySniperduration = allowDodge ? 600.0f : 0.0f;

        ref float sawEnemySniperTimestamp = ref sawEnemySniperTimer.Timestamp;
        sawEnemySniperTimestamp = allowDodge ? now + sawEnemySniperduration : -1.0f;

        ref float sawEnemySniperTimescale = ref sawEnemySniperTimer.Timescale;
        sawEnemySniperTimescale = 1.0f;
        // Teammate Stuck Fix
        ref bool IsWaitingBehindFriend = ref bot.IsWaitingBehindFriend;
        IsWaitingBehindFriend = false;

        CountdownTimer politeTimer = bot.PoliteTimer;

        ref float politeTimerDuration = ref politeTimer.Duration;
        politeTimerDuration = 0.0f;

        ref float politeTimerTimestamp = ref politeTimer.Timestamp;
        politeTimerTimestamp = 0.0f;

        ref float politeTimerTimescale = ref politeTimer.Timescale;
        politeTimerTimescale = 1.0f;

    }
}
