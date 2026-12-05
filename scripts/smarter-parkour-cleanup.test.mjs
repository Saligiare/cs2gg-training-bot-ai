import test from 'node:test'
import assert from 'node:assert/strict'
import { mkdtempSync, readFileSync, writeFileSync, rmSync } from 'node:fs'
import { tmpdir } from 'node:os'
import path from 'node:path'
import { spawnSync } from 'node:child_process'

function member(source, signature) {
  const start = source.indexOf(signature)
  assert.ok(start >= 0, `missing production member ${signature}`)
  const brace = source.indexOf('{', start)
  let depth = 0
  for (let i = brace; i < source.length; i++) {
    if (source[i] === '{') depth++
    if (source[i] === '}' && --depth === 0) return source.slice(start, i + 1)
  }
  throw new Error(`unclosed production member ${signature}`)
}

test('production Smarter cleanup preserves combat and a replacement pawn AI lock', () => {
  const directory = mkdtempSync(path.join(tmpdir(), 'cs2gg-parkour-cleanup-'))
  try {
    const source = readFileSync(new URL('../smarter/BotState.Parkour.cs', import.meta.url), 'utf8')
    const members = ['private enum PursuitEnd', 'private sealed class ParkourPawn(', 'private void FinishParkourApproach(', 'private void CancelParkour(']
      .map(signature => member(source, signature)).join('\n')
    writeFileSync(path.join(directory, 'Verify.csproj'), '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup></Project>')
    // Cleanup members are production source. Native and input-state endpoints
    // are strict fakes; PlatformJumpInput cancellation has separate C# tests.
    writeFileSync(path.join(directory, 'Program.cs'), String.raw`
using System.Numerics;
interface IBotControllerApi { }
sealed class Commands:IBotControllerApi {public bool AllLocked=true;public int Tokens=3;}
interface IJumpPulseChannel { }
sealed class SmarterJumpState(IJumpPulseChannel? jumpPulse = null,Func<float>? maximumGroundSpeed = null) {
 public bool? ReleasedAiLock;
 public void Cancel(IBotControllerApi api,int slot,Action finish,bool releaseAiLock=true){
  ReleasedAiLock=releaseAiLock;var commands=(Commands)api;commands.Tokens=0;
  if(releaseAiLock)commands.AllLocked=false;finish();
 }
}
sealed class CCSBot {public bool IsAttacking;public nint Handle=1001;}
sealed class Origin {public float X,Y,Z;}
sealed class CCSPlayerPawn {public bool IsValid=true;public int LifeState;public nint Handle;public Origin? AbsOrigin=new();public CCSBot? Bot=new();}
sealed class PawnRef {public CCSPlayerPawn? Value;}
sealed class Controller {public PawnRef PlayerPawn=new();}
static class Utilities {public static Controller? Current;public static Controller? GetPlayerFromSlot(int slot)=>Current;}
sealed class TrainingMovementArea {}
sealed class TrainingSearchScope { public TrainingMovementArea Area { get; } = new(); }
sealed class AreaSearchTask {}
record struct NavigationSearchCandidate(long Id,int AreaId,Vector3 Position);
record struct NavigationIngressGoal(Vector3 Position,float Distance);
enum ArenaPhase{Search,Approach,Traverse,Combat,Blocked,Suspended,Pursuit}
sealed class SmarterNativeTaskDriver {
 public bool Owned=true;public int Moves;
 public bool OwnsGoal(CCSBot bot,Vector3 goal)=>Owned;
 public bool EnsureMoveTo(CCSBot bot,Vector3 goal){Moves++;return true;}
 public bool Retire(CCSBot bot){if(!Owned)return false;Moves++;return true;}
 public void DiscardRoute(nint bot){}
 public void Discard(nint bot){}
}
sealed class BotState {
 private readonly Dictionary<int,ParkourPawn> _parkourPawns=[];
 private IBotControllerApi? _botController;
 private SmarterNativeTaskDriver? _parkourNative;
 private Func<int,int>? _trainingMovementOwner;
 private Routes? _parkourRoutes;
 sealed class Routes { public void Forget(nint pawn){} }
 private void EndArenaEvidence(int slot,ParkourPawn actor,string reason){}
` + members + String.raw`
 static void Check(bool value,string why){if(!value)throw new Exception(why);}
 public static void Main(){
  var commands=new Commands();var native=new SmarterNativeTaskDriver();
  var plugin=new BotState{_botController=commands,_parkourNative=native};
  var pawn=new CCSPlayerPawn{Handle=100};var actor=new ParkourPawn(100,new(),"scope"){Goal=new(10,20,30),AllowCombat=true};
  pawn.Bot!.IsAttacking=true;native.Owned=false;
  plugin.FinishParkourApproach(pawn.Bot,actor);
  Check(native.Moves==0&&actor.Goal is null,"completion must clear bookkeeping without overriding native combat");
  pawn.Bot.IsAttacking=false;actor.AllowCombat=false;actor.Goal=new(10,20,30);native.Owned=false;
  plugin.FinishParkourApproach(pawn.Bot,actor);
  Check(native.Moves==0&&actor.Goal is null,"an unrelated native goal is never canceled");
  actor.Goal=new(10,20,30);actor.AllowCombat=true;native.Owned=true;
  plugin.FinishParkourApproach(pawn.Bot,actor);
  Check(native.Moves==1&&actor.Goal is null,"withdrawing ownership for combat must still retire our active old MoveTo goal");

  native.Moves=0;actor=new(100,new(),"scope"){Goal=new(10,20,30)};plugin._parkourPawns[1]=actor;
  Utilities.Current=new(){PlayerPawn=new(){Value=new(){Handle=200}}};
  plugin.CancelParkour(1);
  Check(commands.Tokens==0&&commands.AllLocked&&actor.State.ReleasedAiLock==false&&native.Moves==0&&!plugin._parkourPawns.ContainsKey(1),
   "slot replacement cancels old input tokens but preserves the new pawn's AI lock and native movement");

  commands.Tokens=3;commands.AllLocked=true;actor=new(100,new(),"scope"){Goal=new(10,20,30),AllowCombat=true};plugin._parkourPawns[1]=actor;
  Utilities.Current=new(){PlayerPawn=new(){Value=pawn}};pawn.Bot.IsAttacking=true;native.Owned=false;
  plugin.CancelParkour(1);
  Check(commands.Tokens==0&&!commands.AllLocked&&actor.State.ReleasedAiLock==true&&native.Moves==0,
   "same-pawn cleanup releases its input/AI scope while preserving current combat");
  native.Owned=true;plugin._trainingMovementOwner=_=>1;
  actor=new(100,new(),"scope"){Goal=new(10,20,30)};plugin._parkourPawns[1]=actor;
  plugin.CancelParkour(1);
  Check(native.Moves==0&&!plugin._parkourPawns.ContainsKey(1),
   "same-pawn old scope teardown cannot retire a new generation's ingress at the identical destination");
  commands.Tokens=3;commands.AllLocked=true;actor=new(100,new(),"scope");plugin._parkourPawns[1]=actor;Utilities.Current=null;
  plugin.CancelParkour(1);
  Check(commands.Tokens==0&&!commands.AllLocked&&actor.State.ReleasedAiLock==true,
   "disconnect cleanup releases the old slot scope even without a live pawn");
  Console.WriteLine("Production parkour cleanup passed: owned goals, native combat, pawn replacement and disconnect.");
 }
}
`)
    const result = spawnSync('dotnet', ['run', '--project', path.join(directory, 'Verify.csproj')], { encoding: 'utf8', timeout: 120_000 })
    assert.equal(result.status, 0, result.stdout + result.stderr)
  } finally { rmSync(directory, { recursive: true, force: true }) }
})
