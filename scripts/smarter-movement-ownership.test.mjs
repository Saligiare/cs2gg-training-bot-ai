import test from 'node:test'
import assert from 'node:assert/strict'
import {mkdtempSync,readFileSync,writeFileSync,rmSync} from 'node:fs'
import {tmpdir} from 'node:os'
import path from 'node:path'
import {spawnSync} from 'node:child_process'

test('production tick and weapon-fire callbacks respect the movement owner', () => {
  const directory=mkdtempSync(path.join(tmpdir(),'cs2gg-owner-'))
  try {
    for (const name of ['BotState.Tick.cs','BotState.Behavior.cs','BotState.Combat.cs','BotState.Movement.cs','TrainingMovementGuard.cs'])
      writeFileSync(path.join(directory,name),readFileSync(new URL(`../smarter/${name}`,import.meta.url)))
    writeFileSync(path.join(directory,'TrainingAiEvidence.cs'),readFileSync(new URL('../bridge/TrainingAiEvidence.cs',import.meta.url)))
    writeFileSync(path.join(directory,'Verify.csproj'),'<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup></Project>')
    writeFileSync(path.join(directory,'Program.cs'),String.raw`
namespace CounterStrikeSharp.API.Modules.Utils {
 public class Vector { public float X=200,Y=0,Z=0; }
 public class CountdownTimer { public float Duration,Timestamp,Timescale; }
}
namespace CounterStrikeSharp.API.Core {
 using CounterStrikeSharp.API.Modules.Utils;
 public enum HookResult { Continue }
 public class GameEventInfo {}
 public class EventWeaponFire { public CCSPlayerController Userid=CounterStrikeSharp.API.Utilities.Player; }
 public class EventDoorOpen { public CCSPlayerController? Userid; }
 public class EventDoorClose { public CCSPlayerController? Userid; }
 public class CCSBot {
  public bool IsAttacking=true,EyeAnglesUnderPathFinderControl,IsAimingAtEnemy,IsCrouching,IsRunning,Stuck;
  public bool AllowActive,IsRapidFiring,IsEnemySniperVisible,IsWaitingBehindFriend,HasVisitedEnemySpawn;
  private bool sleeping=true;
  public int BehaviorWrites;
  public ref bool IsSleeping {get{BehaviorWrites++;return ref sleeping;}}
  public float FireWeaponTimestamp=91,SafeTime,LookAroundStateTimestamp,PeripheralTimestamp;
  public int CheckedHidingSpotCount;
  public CountdownTimer AlertTimer=new(),IgnoreEnemiesTimer=new(),PanicTimer=new(),SurpriseTimer=new(),SawEnemySniperTimer=new(),PoliteTimer=new();
  public int RecoveryReads;
  public ref bool IsStuck { get { RecoveryReads++; return ref Stuck; } }
  public float InhibitLookAroundTimestamp,JumpTimestamp;
  public CountdownTimer SneakTimer=new(),StuckJumpTimer=new(),RepathTimer=new();
 }
 public class W { public string DesignerName="weapon_ak47"; }
 public class WeaponHandle { public W Value=new(); }
 public class Weapons { public WeaponHandle ActiveWeapon=new(); }
 public enum MoveType_t { MOVETYPE_WALK, MOVETYPE_LADDER }
 public class Ground { public bool IsValid=true; }
 public class CCSPlayer_MovementServices { public Vector? LadderNormal; }
 public class CCSPlayerPawn {
  public bool IsValid=true,IsDefusing; public MoveType_t MoveType; public CCSBot Bot=new();
  public nint Handle=101;public int NumSpawns;
  public Vector AbsVelocity=new(),EyeAngles=new(),AbsOrigin=new(); public Weapons WeaponServices=new();
  public Ground? GroundEntity=new(); public int MovementReads,MapReads;
  public CCSPlayer_MovementServices? MovementServices { get { MovementReads++; return null; } }
 }
 public class CCSPlayerController { public bool IsValid=true,IsBot=true,HasBeenControlledByPlayerThisRound=false; public int Index=1,Slot=0; public PawnHandle PlayerPawn=new(); }
 public class PawnHandle { public CCSPlayerPawn Value=new(); }
}
namespace CounterStrikeSharp.API {
 public static class NativeAPI { public static int GetMaxClients()=>1; }
 public static class Server { public static float CurrentTime=>1; public static string MapName { get { Utilities.Player.PlayerPawn.Value.MapReads++; return "de_mirage"; } } }
 public static class Utilities { public static Core.CCSPlayerController Player=new(); public static Core.CCSPlayerController GetPlayerFromSlot(int slot)=>Player; }
}
namespace CounterStrikeSharp.API.Core.Capabilities {
 public class PluginCapability<T>(string name){public T Get()=>Capabilities.Resolve<T>(name);}
 public static class Capabilities {public static object? Settings;public static T Resolve<T>(string name)=>(T)Settings!;}
}
namespace BotState {
 using CounterStrikeSharp.API;
 using CounterStrikeSharp.API.Core;
 public partial class BotState {
  private Random _random=new(1);
  private Func<int,bool>? _parkourEnabled;
  private Func<int,string?>? _searchScope;
  private bool activeJump;
  private bool approach;
  private void CancelParkour(int slot){activeJump=false;approach=false;}
  private bool HasParkourInput(int slot)=>activeJump;
  private bool HasParkourApproach(int slot)=>approach;
  private bool HasArenaMovement(int slot)=>approach;
  private bool IsArenaMeleeRush(int slot)=>false;
  private void RecordArenaRifleContact(CCSPlayerController player,CCSPlayerPawn pawn,CCSBot bot){}
  private void FailArenaRuntime(int slot,Exception error)=>throw new Exception("unexpected arena fixture failure",error);
  private bool UpdateParkour(CCSPlayerController player,CCSPlayerPawn pawn,CCSBot bot,float now)=>activeJump;
  private int behavior=>CurrentPawn.Bot.BehaviorWrites;
  private bool nativeTiming=>behavior>0&&CurrentPawn.Bot.FireWeaponTimestamp==91;
  private static CCSPlayerPawn CurrentPawn=>Utilities.Player.PlayerPawn.Value;
  private int movement=>CurrentPawn.MovementReads;
  private int recovery=>CurrentPawn.Bot.RecoveryReads;
  private int map=>CurrentPawn.MapReads;
  private int attackActions;
  private void ObserveArenaAttackAction(CCSPlayerController shooter){attackActions++;}
  private void ProcessFlashbangAvoidance(){} private void ExpireReveals(float now){}
  private void InterruptReload(CCSPlayerController p,CCSPlayerPawn pawn,CCSBot b,float now){}
  private static bool HasActiveArenaKnife(CCSPlayerPawn pawn)=>pawn.WeaponServices.ActiveWeapon.Value.DesignerName=="weapon_knife";
  private void ResetParkour(){}
  public static void Main(){
   var failures=new List<string>();
   foreach(int owner in new[]{0,1,2}){
    var plugin=new BotState{_trainingMovementOwner=_=>owner};
    CounterStrikeSharp.API.Utilities.Player=new();
    var pawn=CounterStrikeSharp.API.Utilities.Player.PlayerPawn.Value;
    pawn.AbsVelocity.X=200;pawn.Bot.IsCrouching=true;
    plugin._lastLateralDir[1]=1;plugin._hasFiredThisAttack.Add(1);
    pawn.WeaponServices.ActiveWeapon.Value.DesignerName="weapon_awp";
    plugin.OnTick();
    if(plugin.behavior!=(owner==2?0:1)||plugin.movement!=(owner==0?1:0)||plugin.recovery!=(owner==0?1:0)||plugin.map!=(owner==0?1:0))throw new Exception("tick ownership "+owner);
    if(plugin.nativeTiming!=(owner==1))failures.Add("rifle ingress must preserve native firing timers before publishing a released scope");
    if(owner!=0 && (pawn.AbsVelocity.X!=200||pawn.AbsVelocity.Y!=0))failures.Add("owned ingress/jump received sniper velocity kick: owner="+owner);
    if(plugin._prevIsAttacking.ContainsKey(1)!=(owner==0))failures.Add("combat tick crossed movement ownership: owner="+owner);
    pawn.WeaponServices.ActiveWeapon.Value.DesignerName="weapon_ak47";
    pawn.AbsVelocity.X=200;pawn.AbsVelocity.Y=0;
    pawn.Bot.SneakTimer.Duration=91;plugin._hasFiredThisAttack.Clear();
    plugin.OnWeaponFire(new(),new());
    if(pawn.AbsVelocity.X!=(owner==0?0:200))failures.Add("weapon-fire counter-strafe ownership "+owner);
    if(pawn.Bot.SneakTimer.Duration!=(owner==0?0:91))failures.Add("weapon-fire stance writer ownership "+owner);
    if(plugin._hasFiredThisAttack.Contains(1)!=(owner==0))failures.Add("weapon-fire combat state ownership "+owner);
    if(plugin.attackActions!=(owner==0?1:0))failures.Add("weapon-fire evidence crossed movement ownership "+owner);
   }
   int ingressOwner=1;
   CounterStrikeSharp.API.Utilities.Player=new();
   var handoff=new BotState{_trainingMovementOwner=_=>ingressOwner};
   var arriving=CounterStrikeSharp.API.Utilities.Player.PlayerPawn.Value;
   arriving.Bot.IsAttacking=false;arriving.Bot.IsAimingAtEnemy=true;
   handoff.OnTick();
   if(arriving.Bot.IsAttacking||handoff.behavior!=1||handoff.movement!=0)
    failures.Add("ingress must keep behavior without combat activation or movement replacement");
   ingressOwner=0;handoff.OnTick();
   if(!arriving.Bot.IsAttacking||handoff.behavior!=2||handoff.movement!=1||handoff.recovery!=1)
    failures.Add("completed ingress must immediately restore original combat and movement");
   arriving.AbsVelocity.X=200;handoff.OnWeaponFire(new(),new());
   if(arriving.AbsVelocity.X!=0||!handoff._hasFiredThisAttack.Contains(1))
    failures.Add("completed ingress must restore weapon-fire counter-strafe");
   if(failures.Count>0)throw new Exception(string.Join("; ",failures));
   Utilities.Player=new();
   var vanilla=new BotState();vanilla.OnTick();if(vanilla.recovery!=1||vanilla.movement!=1)throw new Exception("optional owner fallback");
   Utilities.Player=new();
   var jumping=new BotState{_trainingMovementOwner=_=>0,_parkourEnabled=_=>true,_searchScope=_=>"scope",activeJump=true};
   var airbornePawn=CounterStrikeSharp.API.Utilities.Player.PlayerPawn.Value;
   airbornePawn.AbsVelocity.X=200;airbornePawn.AbsVelocity.Y=0;
   jumping.OnTick();jumping.OnWeaponFire(new(),new());
   if(jumping.movement!=0||jumping.recovery!=0||jumping.behavior!=0||airbornePawn.AbsVelocity.X!=200)
    throw new Exception("Smarter's own active jump received legacy movement/combat writes");
   jumping.activeJump=false;jumping.OnTick();
   if(jumping.movement!=1||jumping.recovery!=0||jumping.behavior!=1)
    throw new Exception("landing must restore native combat without legacy stuck-jump recovery");
   Utilities.Player=new();
   var approaching=new BotState{_trainingMovementOwner=_=>0,_parkourEnabled=_=>true,_searchScope=_=>"scope",approach=true};
   approaching.OnTick();
   if(approaching.behavior!=1||approaching.movement!=0||approaching.recovery!=0||approaching.map!=0)
    throw new Exception("the scoped native approach excludes all competing legacy movement writers");
   var scopedPawn=CounterStrikeSharp.API.Utilities.Player.PlayerPawn.Value;
   scopedPawn.AbsVelocity.X=200;scopedPawn.Bot.SneakTimer.Duration=91;
   approaching.OnWeaponFire(new(),new());
   if(scopedPawn.AbsVelocity.X!=200||scopedPawn.Bot.SneakTimer.Duration!=91||approaching._prevIsAttacking.ContainsKey(1)||approaching.attackActions!=0)
    throw new Exception("arena search/approach crossed combat velocity, stance or state ownership");
   approaching.approach=false;approaching.OnTick();approaching.OnWeaponFire(new(),new());
   if(!approaching._prevIsAttacking.ContainsKey(1)||scopedPawn.AbsVelocity.X!=0||approaching.attackActions!=1)
    throw new Exception("arena combat handoff failed to restore original combat writers");
   Utilities.Player=new();
   jumping.activeJump=true;CounterStrikeSharp.API.Utilities.Player.HasBeenControlledByPlayerThisRound=true;
   jumping.OnTick();
   if(jumping.activeJump)throw new Exception("human takeover retained an active bot input lease");
   CounterStrikeSharp.API.Utilities.Player.HasBeenControlledByPlayerThisRound=false;
   jumping.activeJump=true;CurrentPawn.IsValid=false;jumping.OnTick();
   if(jumping.activeJump)throw new Exception("invalid pawn retained an active bot input lease");
   Utilities.Player=new();
   var arenaCombat=new BotState{_searchScope=_=>"scope"};
   var nativePawn=CurrentPawn;
   nativePawn.GroundEntity=null;nativePawn.AbsVelocity.X=80;
   nativePawn.Bot.IsAttacking=false;nativePawn.Bot.Stuck=true;
   nativePawn.Bot.JumpTimestamp=27;nativePawn.Bot.StuckJumpTimer.Duration=3;
   for (int tick=0;tick<8;tick++)arenaCombat.OnTick();
   if(nativePawn.AbsVelocity.X!=80||nativePawn.Bot.IsCrouching||nativePawn.Bot.JumpTimestamp!=27||
      nativePawn.Bot.StuckJumpTimer.Duration!=3||!arenaCombat._cachedInAir[1]||arenaCombat.recovery!=0||arenaCombat.map!=0)
    throw new Exception("scoped native air movement must remain native; legacy forward boost, forced crouch and repeated stuck-jump timer reset are forbidden");
   arenaCombat.OnWeaponFire(new(),new());
   if(nativePawn.AbsVelocity.X!=80)throw new Exception("scoped rifle counter-strafe must still skip an airborne pawn");
   nativePawn.MoveType=MoveType_t.MOVETYPE_LADDER;arenaCombat.OnTick();arenaCombat.OnWeaponFire(new(),new());
   if(nativePawn.AbsVelocity.X!=80||!arenaCombat._cachedNearLadder[1])throw new Exception("native ladder movement or detection changed");
   Utilities.Player=new();
   var ordinary=CurrentPawn;
   ordinary.GroundEntity=null;ordinary.AbsVelocity.X=80;
   ordinary.Bot.IsAttacking=false;ordinary.Bot.Stuck=true;
   ordinary.Bot.JumpTimestamp=27;ordinary.Bot.StuckJumpTimer.Duration=3;
   new BotState().OnTick();
   if(ordinary.AbsVelocity.X<=80||!ordinary.Bot.IsCrouching||ordinary.Bot.JumpTimestamp!=0||ordinary.Bot.StuckJumpTimer.Duration!=0)
    throw new Exception("legacy upstream movement assist must remain available to ordinary bots");
   foreach(int difficulty in new[]{0,1,2,3})foreach(int owner in new[]{0,1,2}){
    Utilities.Player=new();var combatPawn=CurrentPawn;
    combatPawn.Bot.IsAttacking=false;combatPawn.Bot.IsAimingAtEnemy=true;
    combatPawn.Bot.PanicTimer.Duration=7;combatPawn.Bot.PanicTimer.Timestamp=11;
    combatPawn.Bot.SurpriseTimer.Duration=13;combatPawn.Bot.SurpriseTimer.Timestamp=17;
    CounterStrikeSharp.API.Core.Capabilities.Capabilities.Settings=(Func<int,(int Difficulty,bool Rifle)>)(_=>(difficulty,true));
    var selected=new BotState{_trainingMovementOwner=_=>owner,_searchScope=_=>owner==0?"scope":null};
    selected.ResolveTrainingCombatSettings();
    selected.OnTick();
    bool enhanced=difficulty==3&&owner!=2;
    bool clearPanic=difficulty>=1&&owner!=2,clearSurprise=difficulty>=2&&owner!=2;
    if(combatPawn.Bot.FireWeaponTimestamp!=(enhanced?0:91)||combatPawn.Bot.IsRapidFiring!=enhanced||
       combatPawn.Bot.PanicTimer.Duration!=(clearPanic?0:7)||combatPawn.Bot.PanicTimer.Timestamp!=(clearPanic?0:11)||
       combatPawn.Bot.SurpriseTimer.Duration!=(clearSurprise?0:13)||combatPawn.Bot.SurpriseTimer.Timestamp!=(clearSurprise?0:17))
     throw new Exception($"actual firing/reaction overrides do not match selected difficulty={difficulty} owner={owner}");
    if(combatPawn.Bot.IsAttacking!=(difficulty>=2&&owner==0))
     throw new Exception($"aimed native Attack activation must be hard/expert only after handoff: difficulty={difficulty} owner={owner}");
    if(owner!=2){
     int reports=File.ReadAllLines(Path.Combine(Environment.GetEnvironmentVariable("CS2GG_TRAINING_AI_WRITE_PATH")!,"cs2gg-aim-runtime.log")).Count(line=>line.Contains("aim.ai.combat_policy"));
     selected.OnTick();
     if(File.ReadAllLines(Path.Combine(Environment.GetEnvironmentVariable("CS2GG_TRAINING_AI_WRITE_PATH")!,"cs2gg-aim-runtime.log")).Count(line=>line.Contains("aim.ai.combat_policy"))!=reports)
      throw new Exception("unchanged life and combat policy must not log every tick");
    }
   }
   foreach(bool configuredRifle in new[]{false,true})foreach(int difficulty in new[]{0,3}){
    Utilities.Player=new();var knifePawn=CurrentPawn;
    knifePawn.WeaponServices.ActiveWeapon.Value.DesignerName="weapon_knife";
    knifePawn.Bot.IsAttacking=false;knifePawn.Bot.IsAimingAtEnemy=true;
    var knifePolicy=new BotState{_searchScope=_=>"scope",_trainingCombatSettings=_=>(difficulty,configuredRifle)};
    knifePolicy.OnTick();
    if(knifePawn.Bot.FireWeaponTimestamp!=0||!knifePawn.Bot.IsRapidFiring||!knifePawn.Bot.IsAttacking)
     throw new Exception("actual knife branch changed while restoring expert rifles");
   }
   Func<int,(int Difficulty,bool Rifle)>?[] missingMetadata=[null,_=>(-1,false),_=>(99,true),_=>throw new InvalidOperationException("fixture metadata unavailable")];
   foreach(var metadata in missingMetadata)foreach(int owner in new[]{0,1}){
    Utilities.Player=new();var guardedPawn=CurrentPawn;
    guardedPawn.Bot.IsAttacking=false;guardedPawn.Bot.IsAimingAtEnemy=true;
    guardedPawn.Bot.PanicTimer.Duration=7;guardedPawn.Bot.PanicTimer.Timestamp=11;
    guardedPawn.Bot.SurpriseTimer.Duration=13;guardedPawn.Bot.SurpriseTimer.Timestamp=17;
    var guarded=new BotState{_trainingMovementOwner=_=>owner,_searchScope=_=>owner==0?"scope":null,_trainingCombatSettings=metadata};
    guarded.OnTick();
    if(guardedPawn.Bot.FireWeaponTimestamp!=91||guardedPawn.Bot.IsRapidFiring||guardedPawn.Bot.IsAttacking||
       guardedPawn.Bot.PanicTimer.Duration!=7||guardedPawn.Bot.PanicTimer.Timestamp!=11||
       guardedPawn.Bot.SurpriseTimer.Duration!=13||guardedPawn.Bot.SurpriseTimer.Timestamp!=17)
     throw new Exception("a known training rifle with missing/stale/invalid metadata must keep native combat instead of inheriting unmanaged full enhancements");
   }
   Utilities.Player=new();
   var gunDuringKnifeEquip=new BotState{_searchScope=_=>"scope",_trainingCombatSettings=_=>(3,false)};
   CurrentPawn.Bot.IsAttacking=false;CurrentPawn.Bot.IsAimingAtEnemy=true;gunDuringKnifeEquip.OnTick();
   if(CurrentPawn.Bot.FireWeaponTimestamp!=91||CurrentPawn.Bot.IsRapidFiring||CurrentPawn.Bot.IsAttacking)
    throw new Exception("expert knife configuration must keep existing native timing while its temporary rifle is still equipped");
   Console.WriteLine("Production Tick, Behavior, Movement and Combat preserve movement ownership; four rifle tiers independently gate Panic, Surprise, fire timing and aimed Attack, with unchanged knives.");
  }
 }
}`)
    const run=()=>spawnSync('dotnet',['run','--project',path.join(directory,'Verify.csproj')],{encoding:'utf8',timeout:120_000,env:{...process.env,CS2GG_TRAINING_AI_WRITE_PATH:directory}})
    const result=run()
    assert.equal(result.status,0,result.stdout+result.stderr)
    const journal=readFileSync(path.join(directory,'cs2gg-aim-runtime.log'),'utf8')
    assert.match(journal,/aim\.ai\.combat_policy .*requestedDifficulty=0 configuredWeapon=rifle activeKnife=False strategy=native overrideFireTiming=False clearPanic=False clearSurprise=False forceAimedAttack=False/)
    assert.match(journal,/aim\.ai\.combat_policy .*requestedDifficulty=1 configuredWeapon=rifle activeKnife=False strategy=panic_control overrideFireTiming=False clearPanic=True clearSurprise=False forceAimedAttack=False/)
    assert.match(journal,/aim\.ai\.combat_policy .*requestedDifficulty=2 configuredWeapon=rifle activeKnife=False strategy=panic_surprise_aimed_attack overrideFireTiming=False clearPanic=True clearSurprise=True forceAimedAttack=True/)
    assert.match(journal,/aim\.ai\.combat_policy .*requestedDifficulty=3 configuredWeapon=rifle activeKnife=False strategy=upstream_enhanced overrideFireTiming=True clearPanic=True clearSurprise=True forceAimedAttack=True/)
    const guardPath=path.join(directory,'TrainingMovementGuard.cs'),guard=readFileSync(guardPath,'utf8')
    const combatPath=path.join(directory,'BotState.Combat.cs'),combat=readFileSync(combatPath,'utf8')
    const controls=[
      [guardPath,guard,'1 => new(false,true,false,false)','1 => new(false,true,true,false)',/actual firing\/reaction overrides do not match selected difficulty=1 owner=0/,'normal must not clear Surprise'],
      [guardPath,guard,'2 => new(false,true,true,true)','2 => new(true,true,true,true)',/actual firing\/reaction overrides do not match selected difficulty=2 owner=0/,'hard must not clear firing cooldown or enable RapidFire'],
      [guardPath,guard,'3 => Upstream','3 => new(false,true,true,true)',/actual firing\/reaction overrides do not match selected difficulty=3 owner=0/,'expert must restore upstream firing overrides'],
      [combatPath,combat,'if (combatSettings.ForceAimedAttack &&','if (combatSettings.OverrideFireTiming &&',/aimed native Attack activation must be hard\/expert only after handoff: difficulty=2 owner=0/,'hard must retain aimed Attack without using expert firing overrides'],
    ]
    for(const [file,source,before,after,expected,why] of controls){
      assert.ok(source.includes(before))
      writeFileSync(file,source.replace(before,after))
      const rejected=run()
      assert.notEqual(rejected.status,0,why)
      assert.match(rejected.stdout+rejected.stderr,expected)
      writeFileSync(file,source)
    }
  } finally {rmSync(directory,{recursive:true,force:true})}
})
