using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Capabilities;
using CS2GGTrainingAim;

namespace BotState;

internal readonly record struct ArenaCombatSettings(bool OverrideFireTiming,bool ClearPanic,bool ClearSurprise,bool ForceAimedAttack)
{
    public static ArenaCombatSettings Native => default;
    public static ArenaCombatSettings Upstream => new(true,true,true,true);
    public static ArenaCombatSettings TrainingRifle(int difficulty) => difficulty switch {
        1 => new(false,true,false,false),
        2 => new(false,true,true,true),
        3 => Upstream,
        _ => Native,
    };
    public string Strategy => OverrideFireTiming?"upstream_enhanced":ForceAimedAttack?"panic_surprise_aimed_attack":ClearPanic?"panic_control":"native";
}

public partial class BotState
{
    // Training owns route recovery and scripted jump inputs for registered slots.
    private Func<int, int>? _trainingMovementOwner;
    private Func<int,(int Difficulty,bool Rifle)>? _trainingCombatSettings;
    private readonly Dictionary<int,(nint Pawn,int SpawnCount,int Difficulty,bool Rifle,bool Knife,ArenaCombatSettings Policy)> _combatTimingEvidence=[];

    private void ResolveTrainingCombatSettings()
    {
        try { _trainingCombatSettings=new PluginCapability<Func<int,(int Difficulty,bool Rifle)>>("cs2gg:combat-settings").Get(); }
        catch { _trainingCombatSettings=null; }
    }

    private (int Difficulty,bool Rifle) ReadTrainingCombatSettings(int slot)
    {
        try { return _trainingCombatSettings?.Invoke(slot)??(-1,false); }
        catch { return (-1,false); }
    }

    private void ReportCombatTiming(int slot,CCSPlayerPawn pawn,bool trainingScoped,
        (int Difficulty,bool Rifle) settings,bool knife,ArenaCombatSettings policy)
    {
        if(!trainingScoped){_combatTimingEvidence.Remove(slot);return;}
        var current=(pawn.Handle,pawn.NumSpawns,settings.Difficulty,settings.Rifle,knife,policy);
        if(_combatTimingEvidence.TryGetValue(slot,out var previous)&&previous==current)return;
        _combatTimingEvidence[slot]=current;
        string strategy=knife?"knife_existing":policy.Strategy;
        string weapon=settings.Difficulty<0?"unavailable":settings.Rifle?"rifle":"knife";
        TrainingAiEvidence.Write($"aim.ai.combat_policy slot={slot} pawn={pawn.Handle:x} spawnCount={pawn.NumSpawns} requestedDifficulty={settings.Difficulty} configuredWeapon={weapon} activeKnife={knife} strategy={strategy} overrideFireTiming={policy.OverrideFireTiming} clearPanic={policy.ClearPanic} clearSurprise={policy.ClearSurprise} forceAimedAttack={policy.ForceAimedAttack}");
    }
}
