using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;

namespace BotState;

public partial class BotState
{
    //---------------------------------------------------------------------------------------
    // Runs bot modules in their original order using one controller traversal.
    private void OnTick()
    {
        ProcessFlashbangAvoidance();
        ExpireReveals(Server.CurrentTime);

        // Server.MaxPlayers can cache the main menu's one-player limit.
        int maxPlayers = NativeAPI.GetMaxClients();
        for (int slot = 0; slot < maxPlayers; slot++)
        {
            var player = Utilities.GetPlayerFromSlot(slot);
            if (player == null || !player.IsValid || !player.IsBot)
            {
                CancelParkour(slot);
                continue;
            }

            var pawn = player.PlayerPawn.Value;
            if (pawn == null || !pawn.IsValid)
            {
                CancelParkour(slot);
                continue;
            }

            var bot = pawn.Bot;
            if (bot == null)
            {
                CancelParkour(slot);
                continue;
            }
            // In case the bot has been taken over
            bool isTakenOver = player.HasBeenControlledByPlayerThisRound;
            if (isTakenOver) { CancelParkour(slot);continue; }

            int idx = (int)player.Index;
            float now = Server.CurrentTime;
            int trainingMovement = _trainingMovementOwner?.Invoke(slot) ?? 0;
            bool arenaScoped = trainingMovement == 0 && _searchScope?.Invoke(slot) is not null;
            if (!arenaScoped) CancelParkour(slot);
            if (trainingMovement == 2) continue;
            bool trainingScoped = trainingMovement != 0 || arenaScoped;
            (int Difficulty,bool Rifle) requestedCombat = trainingScoped ? ReadTrainingCombatSettings(slot) : (-1,false);
            bool activeKnife = trainingScoped && HasActiveArenaKnife(pawn);
            // Reuse the upstream combat overrides in four rifle tiers. Ordinary
            // bots and active knives retain the full upstream behavior.
            var combatSettings = trainingScoped && !activeKnife
                ? requestedCombat.Rifle ? ArenaCombatSettings.TrainingRifle(requestedCombat.Difficulty) : ArenaCombatSettings.Native
                : ArenaCombatSettings.Upstream;
            // Door Stuck Fix
            bool inDoorCooldown = _doorEventCooldown.TryGetValue(idx, out float doorCooldownEnd) && now < doorCooldownEnd;

            if (!HasParkourInput(slot)) {
                ReportCombatTiming(slot,pawn,trainingScoped,requestedCombat,activeKnife,combatSettings);
                UpdateBotBehavior(bot, now, !arenaScoped || !activeKnife, combatSettings);
            }
            // Ingress owns movement until arrival. Combat also writes velocity,
            // stance and attack state, so it must yield with movement helpers.
            if (trainingMovement == 1) continue;
            try { if(UpdateParkour(player,pawn,bot,now))continue; }
            catch(Exception error){FailArenaRuntime(slot,error);continue;}
            if (HasArenaMovement(slot) || IsArenaMeleeRush(slot)) continue;
            InterruptReload(player, pawn, bot, now);
            bool curIsAttacking = UpdateBotCombat(player, pawn, bot, idx, combatSettings);
            if (!UpdateBotMovement(player, pawn, bot, idx, curIsAttacking, inDoorCooldown, arenaScoped) || arenaScoped)
                continue;
            RecoverStuckBot(player, pawn, bot, idx, now, curIsAttacking);
            ApplyMapMovementFix(pawn, bot);
        }
    }
}
