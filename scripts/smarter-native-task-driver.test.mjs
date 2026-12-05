import test from 'node:test'
import assert from 'node:assert/strict'
import {mkdtempSync, readFileSync, writeFileSync, rmSync} from 'node:fs'
import {tmpdir} from 'node:os'
import path from 'node:path'
import {spawnSync} from 'node:child_process'

test('native task hooks retain one goal and classify actual path results across state transitions', (t) => {
  const directory = mkdtempSync(path.join(tmpdir(), 'cs2gg-native-task-'))
  try {
    for (const source of ['smarter/SmarterNativeTaskDriver.cs', 'bridge/NativeMoveTo.cs', 'bridge/NativePathLayout.cs', 'bridge/TrainingMovementArea.cs'])
      writeFileSync(path.join(directory, path.basename(source)), readFileSync(new URL(`../${source}`, import.meta.url)))
    writeFileSync(path.join(directory, 'Verify.csproj'), '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable><AllowUnsafeBlocks>true</AllowUnsafeBlocks></PropertyGroup></Project>')
    writeFileSync(path.join(directory, 'Program.cs'), String.raw`
using System.Numerics;
using System.Runtime.InteropServices;
using BotState;
using CS2GGTrainingAim;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Memory.DynamicFunctions;

namespace CounterStrikeSharp.API.Core {
 public enum HookResult { Continue, Handled }
 public sealed class CCSBot(nint handle) {
  public nint Handle => handle;
  public bool IsAttacking => Marshal.ReadByte(handle+0x5cc)!=0;
  public Timer RepathTimer=new();
 }
 public sealed class Timer { public float Timestamp,Duration,Timescale; }
}
namespace CounterStrikeSharp.API {
 public static class NativeAPI { public static nint FindSignature(string module,string signature)=>throw new Exception("A test must not scan engine memory"); }
 public static class Server { public static float CurrentTime; }
}
namespace CounterStrikeSharp.API.Modules.Memory {
 public static class Addresses { public const string ServerPath="server"; }
 public static class Schema { public static int GetSchemaOffset(string type,string field)=>throw new Exception("A test must not read engine schema"); }
}
namespace CounterStrikeSharp.API.Modules.Utils {
 public sealed class Vector {
  public nint Handle {get;}=Marshal.AllocHGlobal(12);
  public float X {set=>Marshal.WriteInt32(Handle,BitConverter.SingleToInt32Bits(value));}
  public float Y {set=>Marshal.WriteInt32(Handle+4,BitConverter.SingleToInt32Bits(value));}
  public float Z {set=>Marshal.WriteInt32(Handle+8,BitConverter.SingleToInt32Bits(value));}
  public Vector(float x,float y,float z){X=x;Y=y;Z=z;}
  ~Vector(){Marshal.FreeHGlobal(Handle);}
 }
}
namespace CounterStrikeSharp.API.Modules.Memory.DynamicFunctions {
 public enum HookMode { Pre,Post }
 public sealed class DynamicHook(params object[] parameters) {
  public object Result=(byte)0;
  public T GetParam<T>(int index)=>(T)parameters[index];
  public void SetParam<T>(int index,T value)=>parameters[index]=value!;
  public T GetReturn<T>()=>(T)Result;
  public void SetReturn<T>(T result)=>Result=result!;
 }
 public class BaseMemoryFunction {
  public nint Handle=1;
  public bool FailInstall;
  public List<(Func<DynamicHook,HookResult> Callback,HookMode Mode)> Hooks=[];
  public void Hook(Func<DynamicHook,HookResult> callback,HookMode mode){if(FailInstall)throw new InvalidOperationException("hook failure");Hooks.Add((callback,mode));}
  public void Unhook(Func<DynamicHook,HookResult> callback,HookMode mode){if(!Hooks.Remove((callback,mode)))throw new Exception("invalid unhook");}
  public HookResult RunPre(DynamicHook hook){var result=HookResult.Continue;foreach(var entry in Hooks.Where(h=>h.Mode==HookMode.Pre))if(entry.Callback(hook)==HookResult.Handled)result=HookResult.Handled;return result;}
  public void RunPost(DynamicHook hook){foreach(var entry in Hooks.Where(h=>h.Mode==HookMode.Post))entry.Callback(hook);}
 }
 public sealed class MemoryFunctionVoid<A>(string signature):BaseMemoryFunction {
  public void Invoke(A a,bool bypasshook=false)=>throw new Exception("A test must use the injected Idle binding");
 }
 public sealed class MemoryFunctionVoid<A,B>(string signature):BaseMemoryFunction {
  public Action<A,B>? Original;
  public void Invoke(A a,B b,bool bypasshook=false){if(bypasshook||RunPre(new(a!,b!))==HookResult.Continue)Original?.Invoke(a,b);}
 }
 public sealed class MemoryFunctionVoid<A,B,C>(string signature):BaseMemoryFunction {
  public Action<A,B,C,bool>? Original;
  public void Invoke(A a,B b,C c,bool bypasshook=false){if(bypasshook||RunPre(new(a!,b!,c!))==HookResult.Continue)Original!(a,b,c,bypasshook);}
 }
 public sealed class MemoryFunctionWithReturn<A,B,C,D,E,R>(string signature):BaseMemoryFunction;
 public sealed class MemoryFunctionWithReturn<A,B,C,D,R>(string signature):BaseMemoryFunction;
}
namespace CS2GGTrainingAim {
 internal sealed record PlatformJump(Vector3 Takeoff,Vector3 Landing,Vector3? Entry=null,IReadOnlyList<Vector3>? Flight=null);
 internal static class NativeAttackPerception {
  internal const string AttackSignature="attack";
  public static Action<nint,nint,bool> Bind()=>throw new Exception("A test must not resolve native perception");
  public static Dictionary<nint,nint> Enemies=[];
  public static HashSet<nint> VisibleBots=[];
  public static nint VisibleTarget(CCSBot bot)=>VisibleBots.Contains(bot.Handle)?Enemies.GetValueOrDefault(bot.Handle):0;
  public static bool CanResume(CCSBot bot,nint target)=>target!=0&&VisibleTarget(bot)==target;
 }
 internal static class SearchReturn {
  public static bool Near(Vector3 a,Vector3 b,float xy,float z)=>Vector2.DistanceSquared(new(a.X,a.Y),new(b.X,b.Y))<=xy*xy&&MathF.Abs(a.Z-b.Z)<=z;
 }
}
namespace BotState { internal enum NativeTaskFeedback {None,Pending,Following,Arrived,Failed,Interrupted} }

internal sealed class Fixture:IDisposable {
 public readonly nint Address=Marshal.AllocHGlobal(0x6000);
 public CCSBot Bot=>new(Address);
 public readonly NativeMoveTo State=new(0x2e0,0x2e8,0x2f4,0x5c0);
 public NativePathLayout Path=new(0x4f00,0x4e88,0x4f78);
 public readonly MemoryFunctionVoid<nint,nint,int> Move=new("move");
 public readonly MemoryFunctionVoid<nint,nint> Hunt=new("hunt"),Attack=new("attack");
 public readonly MemoryFunctionWithReturn<nint,nint,int,float,nint,byte> Compute=new("compute");
 public readonly MemoryFunctionWithReturn<nint,byte,float,float,int> Follow=new("follow");
 public bool Own=true,BlockAttack,Result=true,Ladder;
 public bool Deferred;
 public float RepathTimestamp;
 public bool ExitAfterCompute;
 public bool FailIdle;
 public int Moves;
 public int IdleTransitions;
 public int Invalidations;
 public readonly List<(nint Bot,nint Enemy,bool AlreadyObserved)> Perceived=[];
 public readonly List<(nint Bot,nint Enemy)> Attacks=[];
 public (Vector3 AirborneOrigin, float GroundZ)? MeleeTarget;
 public readonly List<(nint Bot,Vector3 Raw,Vector3 Normalized)> MeleeAdjustments=[];
 public bool ModelNativeThrottle;
 public nint TrackedEnemy;
 public SmarterNativeTaskDriver Driver=null!;
 public readonly Vector3 Goal=new(100,200,0);
 public Fixture(bool readableEndpoint=false,bool normalizeMeleeChase=false){
  Marshal.Copy(new byte[0x6000],0,Address,0x6000);
  if(readableEndpoint)typeof(NativePathLayout).GetProperty("ReadsEndpoint",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.SetValue(Path,true);
  Driver=new(bot=>bot==Address&&Own,(bot,pawn)=>bot==Address&&BlockAttack,new(State,Path,Move,Hunt,Attack,Compute,Follow,_=>RepathTimestamp,_=>{Invalidations++;RepathTimestamp=-1;},(bot,enemy,observed)=>{
   Perceived.Add((bot,enemy,observed));NativeAttackPerception.Enemies[bot]=enemy;
  },EnterIdle,normalizeMeleeChase),bot=>bot==Address?MeleeTarget:null,(bot,raw,normalized)=>MeleeAdjustments.Add((bot,raw,normalized)),
   (bot,enemy)=>bot!=Address||TrackedEnemy==0||enemy==TrackedEnemy);
  Attack.Original=(bot,enemy)=>{Attacks.Add((bot,enemy));SetAttacking(true);};
  Move.Original=(bot,point,route,bypass)=>{
   Check.True(bypass,"own invocation must bypass only the MoveTo hook");Moves++;
   var destination=Marshal.PtrToStructure<Vector3>(point);
   Marshal.StructureToPtr(destination,bot+State.Goal,false);Marshal.WriteInt32(bot+State.Route,route);
   // Actual native order: ComputePath runs in Enter before CurrentState is assigned.
   var call=new DynamicHook(bot,point,route,100f,(nint)0);
   Check.Equal(Compute.RunPre(call),HookResult.Continue,"own goal ComputePath must pass during Enter");
   bool deferred=Deferred||(ModelNativeThrottle&&RepathTimestamp>10);
   if(!deferred){RepathTimestamp+=0.5f;Marshal.WriteIntPtr(bot+Path.Ladder,Result&&Ladder?(nint)123:0);SetPath(Result?3:0);}
   call.Result=Result&&!deferred?(byte)1:(byte)0;Compute.RunPost(call);
   Marshal.WriteIntPtr(bot+State.CurrentState,ExitAfterCompute?0:bot+State.State);
  };
 }
 public void SetAttacking(bool value)=>Marshal.WriteByte(Address+0x5cc,value?(byte)1:(byte)0);
 public void SetVisibleTarget(nint enemy){
  if(enemy==0)NativeAttackPerception.VisibleBots.Remove(Address);
  else NativeAttackPerception.VisibleBots.Add(Address);
  NativeAttackPerception.Enemies[Address]=enemy;
 }
 private void EnterIdle(nint bot){
  if(FailIdle)throw new InvalidOperationException("retire failure");
  IdleTransitions++;
  Marshal.WriteIntPtr(bot+State.CurrentState,bot+0x220);
  Marshal.WriteIntPtr(bot+Path.Ladder,0);
  SetPath(0);
  SetAttacking(false);
  // Native Idle forgets the enemy handle, but keeps its last visibility flag.
  NativeAttackPerception.Enemies.Remove(bot);
 }
 public void SetPath(int count,int index=0){Marshal.WriteInt32(Address+Path.Length,count);Marshal.WriteInt32(Address+Path.Index,index);}
 public void SetPoint(int index,Vector3 point)=>Marshal.StructureToPtr(point,
  Address+Path.Length-(NativePathLayout.Capacity-index)*NativePathLayout.SegmentStride+0x2c,false);
 public void SetEndpoint(Vector3 point,int count=3){SetPath(count);SetPoint(count-1,point);}
 public void UpdatePath(int status,bool exit=false,bool clear=false){
  var call=new DynamicHook(Address,(byte)1,0f,0f);Follow.RunPre(call);
  if(clear){SetPath(0);Marshal.WriteIntPtr(Address+Path.Ladder,0);}
  call.Result=status;Follow.RunPost(call);
  // The actual MoveTo caller sees the status after our Post and then enters Idle.
  if(exit)Marshal.WriteIntPtr(Address+State.CurrentState,0);
 }
 public NativeTaskFeedback Observe(Vector3? position=null)=>Driver.Observe(Bot,Goal,position??Vector3.Zero);
 public void Dispose(){NativeAttackPerception.Enemies.Remove(Address);NativeAttackPerception.VisibleBots.Remove(Address);Driver.Dispose();Marshal.FreeHGlobal(Address);}
}
internal static class Check {
 public static int Count;
 public static void True(bool actual,string message){Count++;if(!actual)throw new Exception(message);}
 public static void Equal<T>(T actual,T expected,string message){Count++;if(!EqualityComparer<T>.Default.Equals(actual,expected))throw new Exception(message+": "+actual+" != "+expected);}
 public static void Main(){
  nint meleeCallsite=Marshal.AllocHGlobal(64);
  try{
   Marshal.WriteInt32(meleeCallsite+4,48-8);
   Marshal.WriteInt32(meleeCallsite+21,52-25);
   Marshal.WriteInt32(meleeCallsite+36,56-40);
   Marshal.WriteInt32(meleeCallsite+48,BitConverter.SingleToInt32Bits(35.5f));
   Marshal.WriteInt32(meleeCallsite+52,BitConverter.SingleToInt32Bits(100));
   True(SmarterNativeTaskDriver.MatchesMeleeChaseCallsite(meleeCallsite,meleeCallsite+56),"the native chase call targets ComputePath and uses the known height and range");
   True(!SmarterNativeTaskDriver.MatchesMeleeChaseCallsite(meleeCallsite,meleeCallsite+57),"a different callee cannot enable chase normalization");
   Marshal.WriteInt32(meleeCallsite+52,BitConverter.SingleToInt32Bits(90));
   True(!SmarterNativeTaskDriver.MatchesMeleeChaseCallsite(meleeCallsite,meleeCallsite+56),"different chase constants cannot enable normalization");
  }finally{Marshal.FreeHGlobal(meleeCallsite);}
  foreach(bool supportsNativeChase in new[]{false,true})using(var f=new Fixture(normalizeMeleeChase:supportsNativeChase)){
   f.Own=false;
   Vector3 airborne=new(63,5,45), rawGoal=airborne+new Vector3(0,0,35.5f), sameFloorGoal=new(63,5,35.5f);
   f.MeleeTarget=(airborne,0);
   nint point=Marshal.AllocHGlobal(12);
   try{
    Vector3 NativeGoal(Vector3 requested,int route=1,float range=100,nint optionalOut=0){
     Marshal.StructureToPtr(requested,point,false);
     var hook=new DynamicHook(f.Address,point,route,range,optionalOut);
     Equal(f.Compute.RunPre(hook),HookResult.Continue,"native melee path computation still runs");
     Equal(Marshal.PtrToStructure<Vector3>(point),requested,"the caller's original path point is preserved");
     Equal(hook.GetParam<int>(2),route,"normalization keeps the native path mode");
     Equal(hook.GetParam<float>(3),range,"normalization keeps the native range");
     Equal(hook.GetParam<nint>(4),optionalOut,"normalization keeps the native out argument");
     return Marshal.PtrToStructure<Vector3>(hook.GetParam<nint>(1));
    }
    Equal(NativeGoal(rawGoal),supportsNativeChase?sameFloorGoal:rawGoal,"only verified same-floor chase uses grounded height and live XY");
    Equal(NativeGoal(rawGoal,route:0),rawGoal,"another route kind retains the engine target");
    Equal(NativeGoal(rawGoal,range:99),rawGoal,"another range retains the engine target");
    Equal(NativeGoal(rawGoal,optionalOut:123),rawGoal,"another call shape retains the engine target");
    Equal(NativeGoal(rawGoal+Vector3.UnitX),rawGoal+Vector3.UnitX,"a nearby different destination retains the engine target");
    Marshal.WriteIntPtr(f.Address+f.Path.Ladder,123);
    Equal(NativeGoal(rawGoal),rawGoal,"active native ladder pursuit keeps its exact target");
    Marshal.WriteIntPtr(f.Address+f.Path.Ladder,0);
    f.MeleeTarget=(airborne,60);
    Equal(NativeGoal(rawGoal),rawGoal,"a drop below the remembered floor retains the engine target");
    f.MeleeTarget=null;
    Equal(NativeGoal(rawGoal),rawGoal,"uncertain or out-of-scope ground contact retains the engine target");
    Equal(f.MeleeAdjustments.Count,supportsNativeChase?1:0,"only an applied native adjustment produces evidence");
    if(supportsNativeChase)Equal(f.MeleeAdjustments[0],(f.Address,rawGoal,sameFloorGoal),"evidence retains the actual engine and grounded destinations");
   }finally{Marshal.FreeHGlobal(point);}
  }
  using(var f=new Fixture(readableEndpoint:true)){
   var area=new TrainingMovementArea(Vector3.Zero,[[new(-32,-32),new(132,-32),new(132,232),new(-32,232)]]);
   f.Driver.EnsureMoveTo(f.Bot,f.Goal);
   f.SetPoint(0,Vector3.Zero);f.SetPoint(1,new(200,160,0));f.SetPoint(2,f.Goal);
   Equal(f.Driver.InspectPath(f.Bot),(0,(Vector3?)f.Goal),"diagnostics see the actual engine path endpoint");
   Equal(f.Observe(),NativeTaskFeedback.Following,"native chase may follow a detour outside the authored region");
   Equal(f.Driver.Observe(f.Bot,f.Goal,Vector3.Zero,searchArea:area),NativeTaskFeedback.Failed,
    "regional search rejects an outside detour even when the final destination is inside");
  }
  using(var f=new Fixture(readableEndpoint:true)){
   var area=new TrainingMovementArea(Vector3.Zero,[]);
   f.Driver.EnsureMoveTo(f.Bot,f.Goal);
   f.SetPoint(0,Vector3.Zero);f.SetPoint(1,new(64,120,0));f.SetPoint(2,f.Goal);
   Equal(f.Driver.Observe(f.Bot,f.Goal,Vector3.Zero,searchArea:area),NativeTaskFeedback.Following,
    "regional search continues on a proven inside route");
  }
  using(var f=new Fixture()){
   f.Driver.EnsureMoveTo(f.Bot,f.Goal);
   var shortOfRunup=f.Goal-new Vector3(18,0,0);
   Equal(f.Observe(shortOfRunup),NativeTaskFeedback.Arrived,"ordinary regional arrival keeps its existing radius");
   Equal(f.Driver.Observe(f.Bot,f.Goal,shortOfRunup,12),NativeTaskFeedback.Following,"eighteen units short is still following a precise runup goal");
   CounterStrikeSharp.API.Server.CurrentTime=1.6f;
   Equal(f.Driver.Observe(f.Bot,f.Goal,shortOfRunup,12),NativeTaskFeedback.Failed,"a stationary precise approach must expire outside its runup radius");
   Equal(f.Driver.Observe(f.Bot,f.Goal,f.Goal,12),NativeTaskFeedback.Arrived,"physical precise arrival remains successful");
   CounterStrikeSharp.API.Server.CurrentTime=0;
  }
  using(var f=new Fixture(readableEndpoint:true)){
   f.Driver.EnsureMoveTo(f.Bot,f.Goal);f.SetEndpoint(f.Goal);
   f.SetPath(3,2);
   var wrongFloor=f.Goal-new Vector3(10,0,20);
   Equal(f.Observe(wrongFloor),NativeTaskFeedback.Arrived,"ordinary pursuit retains its separate arrival contract");
   Equal(f.Driver.Observe(f.Bot,f.Goal,wrongFloor,arrivalHeightTolerance:16),NativeTaskFeedback.Following,
    "a route waypoint must not report arrival on the floor 20 HU below it");
   CounterStrikeSharp.API.Server.CurrentTime=1.6f;
   Equal(f.Driver.Observe(f.Bot,f.Goal,wrongFloor,arrivalHeightTolerance:16),NativeTaskFeedback.Failed,
    "a stationary lower-floor pawn must expose path failure instead of repeating Arrived");
   Equal(f.Driver.Observe(f.Bot,f.Goal,f.Goal-new Vector3(22,0,16),arrivalHeightTolerance:16),NativeTaskFeedback.Arrived,
    "the waypoint accepts the regular horizontal radius once the pawn reaches its floor");
   CounterStrikeSharp.API.Server.CurrentTime=0;
  }
  using(var f=new Fixture()){
   f.Result=false;f.ExitAfterCompute=true;
   True(f.Driver.EnsureMoveTo(f.Bot,f.Goal),"first assignment issues MoveTo");
   Equal(f.Observe(),NativeTaskFeedback.Failed,"false inside Enter survives exit before tick, not Interrupted/None");
  }
  using(var f=new Fixture()){
   f.Ladder=true;f.Driver.EnsureMoveTo(f.Bot,f.Goal);
   True(f.Path.HasActiveLadder(f.Address),"native ComputePath can install a ladder with its route");
   True(f.Driver.HasActiveLadder(f.Bot,f.Goal)&&!f.Driver.HasActiveLadder(f.Bot,f.Goal+Vector3.UnitX),
    "active ladder observation requires this driver's exact current MoveTo goal");
   Equal(f.Observe(),NativeTaskFeedback.Following,"an active ladder is movement on an already computed path");
   CounterStrikeSharp.API.Server.CurrentTime=1.4f;
   Equal(f.Observe(new(0,0,12)),NativeTaskFeedback.Following,"vertical ladder displacement renews route progress");
   for(int i=0;i<5;i++)True(!f.Driver.EnsureMoveTo(f.Bot,f.Goal),"unchanged live state preserves the ladder route");
   Equal(f.Moves,1,"following a ladder does not issue duplicate MoveTo calls");
   Equal(f.Invalidations,1,"following a ladder retains the native repath timer");
   CounterStrikeSharp.API.Server.CurrentTime=0;
  }
  using(var f=new Fixture()){
   f.ModelNativeThrottle=true;f.RepathTimestamp=1000;f.SetPath(7,4);
   f.Driver.EnsureMoveTo(f.Bot,f.Goal);
   Equal(f.Invalidations,1,"new task invalidates a prior task's future repath timestamp once");
   Equal(Marshal.ReadInt32(f.Address+f.Path.Length),3,"new task actually replaces retained old path instead of following it");
   Equal(f.Observe(),NativeTaskFeedback.Following,"following requires a real compute for the new task");
   f.Own=false;
   True(!f.Driver.EnsureMoveTo(f.Bot,f.Goal+Vector3.UnitX*100),"driver cannot reset combat timer without owning movement");
   Equal(f.Invalidations,1,"combat release preserves native repath timer");
  }
  using(var f=new Fixture()){
   f.Result=false;f.Deferred=true;f.Driver.EnsureMoveTo(f.Bot,f.Goal);
   Equal(f.Observe(),NativeTaskFeedback.Pending,"native repath timer early return is not unreachable");
   Marshal.WriteIntPtr(f.Address+f.State.CurrentState,0);
   Equal(f.Observe(),NativeTaskFeedback.Interrupted,"native Idle after deferred empty path rebinds the same goal");
   f.Deferred=false;f.Result=true;f.Driver.EnsureMoveTo(f.Bot,f.Goal);
   Equal(f.Observe(),NativeTaskFeedback.Following,"native timer expiry accepts the original goal");
  }
  using(var f=new Fixture(readableEndpoint:true)){
   f.Driver.EnsureMoveTo(f.Bot,f.Goal);f.SetEndpoint(f.Goal);
   var waypoint=new Vector3(-40,0,12);f.SetPoint(1,waypoint);f.SetPath(3,1);
   Equal(f.Path.ActiveWaypoint(f.Address),(1,(Vector3?)waypoint),"the native progress check must read the current waypoint, not the path endpoint");
   Equal(f.Path.ActivePath(f.Address).Endpoint,(Vector3?)f.Goal,"waypoint observation does not change the original destination");
   Equal(f.Observe(),NativeTaskFeedback.Following,"native segment starts with a real following path");
   f.UpdatePath(2,exit:true,clear:true);
   Equal(f.Observe(),NativeTaskFeedback.Failed,"native segment failure survives path reset and Idle away from endpoint instead of rebinding the same stuck goal");
   True(f.Driver.EnsureMoveTo(f.Bot,f.Goal+Vector3.UnitX*100),"next regional candidate can acquire a fresh native task after failure");
   Equal(f.Driver.Observe(f.Bot,f.Goal+Vector3.UnitX*100,Vector3.Zero),NativeTaskFeedback.Following,"old terminal failure cannot poison the next candidate");
  }
  foreach(int terminal in new[]{1,2})using(var f=new Fixture()){
   f.Ladder=true;f.Driver.EnsureMoveTo(f.Bot,f.Goal);
   f.UpdatePath(terminal,exit:true);
   True(!f.Driver.HasActiveLadder(f.Bot,f.Goal),"the old ladder is not owned after MoveTo ends");
   Equal(f.Observe(),NativeTaskFeedback.Failed,"an old ladder pointer cannot hide a terminal path result");
  }
  using(var f=new Fixture()){
   f.ModelNativeThrottle=true;f.Ladder=true;f.Driver.EnsureMoveTo(f.Bot,f.Goal);
   f.UpdatePath(2,exit:true);
   f.SetPath(7,4);f.Ladder=false;f.RepathTimestamp=1000;
   True(f.Driver.EnsureMoveTo(f.Bot,f.Goal),"an old ladder pointer does not block explicit rebinding after Idle");
   Equal(f.Moves,2,"an explicit rebind creates exactly one fresh MoveTo binding");
   Equal(f.Invalidations,2,"rebind invalidates the old native timer");
   Equal(Marshal.ReadInt32(f.Address+f.Path.Length),3,"explicit rebind computes a real path instead of following a retained old route");
   Equal(f.Observe(),NativeTaskFeedback.Following,"rebind resumes actual native following without a throttled empty result");
  }
  foreach(bool foreignRoute in new[]{false,true})using(var f=new Fixture()){
   f.Ladder=true;f.Driver.EnsureMoveTo(f.Bot,f.Goal);
   var foreign=foreignRoute?f.Goal:new Vector3(900,800,0);
   Marshal.StructureToPtr(foreign,f.Address+f.State.Goal,false);
   if(foreignRoute)Marshal.WriteInt32(f.Address+f.State.Route,2);
   f.Own=false;
   True(!f.Driver.OwnsGoal(f.Bot,f.Goal),"goal ownership requires unchanged native XYZ and route");
   True(!f.Driver.Retire(f.Bot),"retirement leaves a foreign native goal or route intact");
   Equal(Marshal.ReadIntPtr(f.Address+f.Path.Ladder),(nint)123,"retirement preserves the foreign task's ladder");
   Equal(Marshal.PtrToStructure<Vector3>(f.Address+f.State.Goal),foreign,"retirement preserves foreign native XYZ");
   Equal(Marshal.ReadInt32(f.Address+f.State.Route),foreignRoute?2:1,"retirement preserves foreign native route");
   Equal(f.Moves,1,"foreign task receives no retirement MoveTo call");
   Equal(f.IdleTransitions,0,"foreign task never enters Idle");
   Equal(f.Invalidations,1,"foreign task retains its native repath timer");
  }
  using(var f=new Fixture()){
   f.Driver.EnsureMoveTo(f.Bot,f.Goal);f.UpdatePath(0);
   Equal(f.Observe(),NativeTaskFeedback.Following,"native progress status does not change the task");
   f.UpdatePath(1,exit:true,clear:true);
   Equal(f.Observe(),NativeTaskFeedback.Failed,"a native partial/far endpoint fails the requested goal even when native point access is unavailable");
   Equal(f.Observe(f.Goal),NativeTaskFeedback.Arrived,"physical requested-goal arrival remains decisive");
  }
  using(var f=new Fixture()){
   f.Driver.EnsureMoveTo(f.Bot,f.Goal);
   Equal(f.Observe(),NativeTaskFeedback.Following,"a newly active native path gets time to move");
   CounterStrikeSharp.API.Server.CurrentTime=1.4f;
   Equal(f.Observe(new(8,0,0)),NativeTaskFeedback.Following,"real displacement renews the current route");
   CounterStrikeSharp.API.Server.CurrentTime=2.8f;
   Equal(f.Observe(new(8,0,0)),NativeTaskFeedback.Following,"a short wait on a moving route keeps the goal");
   CounterStrikeSharp.API.Server.CurrentTime=3;
   Equal(f.Observe(new(8,0,0)),NativeTaskFeedback.Failed,"an active path with sustained zero movement must release the current goal");
   var replacement=f.Goal+Vector3.UnitX*100;
   True(f.Driver.EnsureMoveTo(f.Bot,replacement),"another native destination can replace the stalled route");
   Equal(f.Driver.Observe(f.Bot,replacement,new(8,0,0)),NativeTaskFeedback.Following,"replacement gets a fresh progress window");
   CounterStrikeSharp.API.Server.CurrentTime=0;
  }
  using(var f=new Fixture(readableEndpoint:true)){
   f.Driver.EnsureMoveTo(f.Bot,f.Goal);
   f.SetPoint(1,new(-100,0,0));f.SetPoint(2,f.Goal);f.SetPath(3,1);
   Equal(f.Observe(),NativeTaskFeedback.Following,"a native detour starts with its current segment, away from its final goal");
   CounterStrikeSharp.API.Server.CurrentTime=1.4f;
   Equal(f.Observe(new(-16,0,0)),NativeTaskFeedback.Following,"moving toward the current waypoint renews progress even away from the destination");
   CounterStrikeSharp.API.Server.CurrentTime=2f;
   Equal(f.Observe(),NativeTaskFeedback.Following,"one reversal keeps the existing progress window");
   CounterStrikeSharp.API.Server.CurrentTime=2.5f;
   Equal(f.Observe(new(-16,0,0)),NativeTaskFeedback.Following,"returning to the previous best position does not advance the path");
   CounterStrikeSharp.API.Server.CurrentTime=3f;
   Equal(f.Observe(),NativeTaskFeedback.Failed,"oscillating around one native waypoint cannot keep the route following indefinitely");
   f.SetPath(3,2);
   Equal(f.Observe(new(-100,0,0)),NativeTaskFeedback.Following,"advancing the native segment renews the same route even farther from the destination");
   CounterStrikeSharp.API.Server.CurrentTime=0;
  }
  using(var f=new Fixture(readableEndpoint:true)){
   f.Driver.EnsureMoveTo(f.Bot,f.Goal);
   f.SetPoint(1,new(-100,0,0));f.SetPoint(2,f.Goal);f.SetPath(3,1);
   Equal(f.Observe(),NativeTaskFeedback.Following,"the current native path initially has a full progress window");
   CounterStrikeSharp.API.Server.CurrentTime=1.4f;
   var goal=new CounterStrikeSharp.API.Modules.Utils.Vector(f.Goal.X,f.Goal.Y,f.Goal.Z);
   var compute=new DynamicHook(f.Address,goal.Handle,1,100f,(nint)0){Result=(byte)1};
   Equal(f.Compute.RunPre(compute),HookResult.Continue,"native can recompute its current approved goal");
   f.SetPoint(2,new(50,40,0));f.SetPoint(3,f.Goal);f.SetPath(4,2);f.Compute.RunPost(compute);
   Equal(f.Observe(),NativeTaskFeedback.Following,"a replacement waypoint receives the remainder of the old progress window");
   CounterStrikeSharp.API.Server.CurrentTime=1.6f;
   Equal(f.Observe(),NativeTaskFeedback.Failed,"recomputing the same goal with a higher segment index is not movement progress");
   CounterStrikeSharp.API.Server.CurrentTime=0;
  }
  using(var f=new Fixture()){
   f.Driver.EnsureMoveTo(f.Bot,f.Goal);
   Equal(f.Observe(),NativeTaskFeedback.Following,"a path without readable points still follows native movement");
   CounterStrikeSharp.API.Server.CurrentTime=.6f;
   Equal(f.Observe(new(8,0,0)),NativeTaskFeedback.Following,"displacement works when the native waypoint is unreadable");
   CounterStrikeSharp.API.Server.CurrentTime=1.5f;
   Equal(f.Observe(new(-8,0,0)),NativeTaskFeedback.Following,"a different position at the same radius preserves the bounded window");
   CounterStrikeSharp.API.Server.CurrentTime=2.2f;
   Equal(f.Observe(new(8,0,0)),NativeTaskFeedback.Failed,"a repeated radius cannot indefinitely renew a path whose points are unreadable");
   CounterStrikeSharp.API.Server.CurrentTime=0;
  }
  foreach(bool foreignState in new[]{false,true})using(var f=new Fixture()){
   f.Driver.EnsureMoveTo(f.Bot,f.Goal);
   if(foreignState)Marshal.WriteIntPtr(f.Address+f.State.CurrentState,f.Address+0x100);
   else f.Own=false;
   f.UpdatePath(2);
   if(foreignState)Marshal.WriteIntPtr(f.Address+f.State.CurrentState,f.Address+f.State.State);
   f.Own=true;
   Equal(f.Observe(),NativeTaskFeedback.Following,"foreign cancellation or combat path failure is not attributed to the arena task");
  }
  using(var f=new Fixture()){
   f.Driver.EnsureMoveTo(f.Bot,f.Goal);
   var stale=new DynamicHook(f.Address,(byte)1,0f,0f);f.Follow.RunPre(stale);
   var replacement=f.Goal+Vector3.UnitX*100;f.Driver.EnsureMoveTo(f.Bot,replacement);
   stale.Result=2;f.Follow.RunPost(stale);
   Equal(f.Driver.Observe(f.Bot,replacement,Vector3.Zero),NativeTaskFeedback.Following,"an old goal's delayed terminal status cannot poison its replacement");
  }
  foreach(bool late in new[]{false,true})using(var f=new Fixture(readableEndpoint:true)){
   f.Driver.EnsureMoveTo(f.Bot,f.Goal);f.SetEndpoint(f.Goal);
   var stale=new DynamicHook(f.Address,(byte)1,0f,0f);
   if(late)f.Follow.RunPre(stale);
   else{
    f.UpdatePath(2,clear:true);
    Equal(f.Observe(),NativeTaskFeedback.Failed,"the native terminal callback ends the old path");
   }
   var goal=new CounterStrikeSharp.API.Modules.Utils.Vector(f.Goal.X,f.Goal.Y,f.Goal.Z);
   var compute=new DynamicHook(f.Address,goal.Handle,1,100f,(nint)0){Result=(byte)1};
   Equal(f.Compute.RunPre(compute),HookResult.Continue,"a real recompute accepts the still-owned requested goal");
   f.SetPoint(1,new(30,40,0));f.SetPoint(2,f.Goal);f.SetPath(3,1);f.Compute.RunPost(compute);
   if(late){stale.Result=2;f.Follow.RunPost(stale);}
   Equal(f.Driver.InspectPath(f.Bot),(1,(Vector3?)f.Goal),"the new reachable path is installed with an active native segment");
   Equal(f.Observe(),NativeTaskFeedback.Following,"a new successful native path must not inherit the prior terminal failure");
   f.UpdatePath(2,exit:true,clear:true);
   Equal(f.Observe(),NativeTaskFeedback.Failed,"terminal failure still applies to its own current path revision");
  }
  using(var f=new Fixture()){
   var observations=(System.Collections.IDictionary)typeof(SmarterNativeTaskDriver)
    .GetField("_pathUpdates",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(f.Driver)!;
   f.Follow.Hook(hook=>{
    if(hook.GetParam<nint>(0)!=f.Address+8)return HookResult.Continue;
    hook.SetReturn(2);return HookResult.Handled;
   },HookMode.Pre);
   var ingress=new DynamicHook(f.Address+8,(byte)1,0f,0f);
   Equal(f.Follow.RunPre(ingress),HookResult.Handled,"ingress supersedes a retained path without invoking Post");
   Equal(observations.Count,0,"a superseded ingress path must not leave a Smarter observation");
   f.Driver.EnsureMoveTo(f.Bot,f.Goal);
   var owned=new DynamicHook(f.Address,(byte)1,0f,0f);
   Equal(f.Follow.RunPre(owned),HookResult.Continue,"owned Follow opens its observation");
   var unrelated=new DynamicHook(f.Address+16,(byte)1,0f,0f){Result=2};
   Equal(f.Follow.RunPre(unrelated),HookResult.Continue,"unrelated Follow continues");
   f.Follow.RunPost(unrelated);
   f.Own=false;
   var unmanagedNested=new DynamicHook(f.Address,(byte)1,0f,0f){Result=2};
   f.Follow.RunPre(unmanagedNested);f.Follow.RunPost(unmanagedNested);
   f.Own=true;
   Equal(f.Observe(),NativeTaskFeedback.Following,"unmanaged terminal results cannot fail the owned route");
   owned.Result=2;f.Follow.RunPost(owned);
   Equal(observations.Count,0,"unmanaged callbacks do not consume the outer owned observation");
   Equal(f.Observe(),NativeTaskFeedback.Failed,"the actual owned terminal result is still delivered");
  }
  using(var f=new Fixture()){
   f.ModelNativeThrottle=true;f.Ladder=true;f.Driver.EnsureMoveTo(f.Bot,f.Goal);
   f.SetPath(7,4);f.RepathTimestamp=1000;
   f.Own=false;f.SetAttacking(true);
   True(f.Driver.Retire(f.Bot),"scope withdrawal or combat yield can retire its exact old MoveTo");
   Equal(f.Moves,1,"retirement does not send a replacement current-position destination");
   Equal(f.IdleTransitions,1,"exact active MoveTo transitions to native Idle once");
   True(f.State.IsIdle(f.Address)&&!f.Bot.IsAttacking,"native Idle clears the old state and attack overlay");
   Equal(f.Invalidations,2,"retirement invalidates the old task's future timer");
   Equal(Marshal.PtrToStructure<Vector3>(f.Address+f.State.Goal),f.Goal,"retirement leaves stored XYZ inactive instead of writing a new goal");
   True(!f.Path.HasActiveLadder(f.Address),"native Idle drops the prior ladder");
   Equal(Marshal.ReadInt32(f.Address+f.Path.Length),0,"native Idle clears the active route without computing a stop path");
   Equal(f.Observe(),NativeTaskFeedback.None,"retirement drops all old task feedback");
   True(!f.Driver.OwnsGoal(f.Bot,f.Goal),"retired coordinates do not remain a managed lease");
   True(!f.Driver.EnsureMoveTo(f.Bot,f.Goal),"retirement does not reacquire scope or combat movement permission");
  }
  using(var f=new Fixture()){
   f.Ladder=true;f.Driver.EnsureMoveTo(f.Bot,f.Goal);
   Marshal.WriteIntPtr(f.Address+f.State.CurrentState,f.Address+0x220);
   True(!f.Driver.Retire(f.Bot),"the ladder pointer does not grant ownership after MoveTo enters Idle");
   Equal(f.IdleTransitions,0,"retirement leaves native Idle alone");
   Equal(f.Moves,1,"retirement issues no new MoveTo or ComputePath");
   True(f.Path.HasActiveLadder(f.Address),"retirement cannot clear an unowned ladder");
   Equal(f.Observe(),NativeTaskFeedback.None,"retirement drops old task feedback even with a live scope");
  }
  foreach(bool foreignState in new[]{false,true})using(var f=new Fixture()){
   f.Ladder=true;f.Driver.EnsureMoveTo(f.Bot,f.Goal);var foreign=new Vector3(900,800,0);
   if(foreignState)Marshal.WriteIntPtr(f.Address+f.State.CurrentState,f.Address+0x100);
   else Marshal.StructureToPtr(foreign,f.Address+f.State.Goal,false);
   f.Own=false;f.RepathTimestamp=1000;
   True(!f.Driver.Retire(f.Bot),"retirement leaves a replacing foreign MoveTo or combat state intact");
   Equal(f.Moves,1,"retirement never sends a goal over a replacing native task");
   Equal(f.IdleTransitions,0,"retirement never enters Idle over a foreign state even with matching stored XYZ");
   Equal(Marshal.ReadIntPtr(f.Address+f.Path.Ladder),(nint)123,"retirement leaves the foreign ladder untouched");
   Equal(f.Invalidations,1,"retirement never changes a replacing task's timer");
   Equal(f.RepathTimestamp,1000f,"foreign task retains its future repath timer");
   Equal(Marshal.PtrToStructure<Vector3>(f.Address+f.State.Goal),foreignState?f.Goal:foreign,"foreign native goal remains unchanged");
   Equal(f.Observe(),NativeTaskFeedback.None,"stale managed feedback is discarded after a foreign replacement");
  }
  using(var f=new Fixture()){
   f.Driver.EnsureMoveTo(f.Bot,f.Goal);f.FailIdle=true;
   try{f.Driver.Retire(f.Bot);throw new Exception("expected retirement failure");}
   catch(InvalidOperationException){}
   Equal(f.Observe(),NativeTaskFeedback.None,"a native retirement exception still discards its temporary lease");
  }
  using(var f=new Fixture()){
   f.Driver.EnsureMoveTo(f.Bot,f.Goal);
   Equal(f.Observe(),NativeTaskFeedback.Following,"accepted native path follows");
   var foreign=new CounterStrikeSharp.API.Modules.Utils.Vector(900,800,0);
   var call=new DynamicHook(f.Address,foreign.Handle,1,100f,(nint)0);
   Equal(f.Compute.RunPre(call),HookResult.Handled,"Investigate/Hunt direct path cannot replace leased goal");
   Equal(call.Result,(byte)0,"rejected path call returns native false");
   f.Compute.RunPost(call); // Also safe on a hook implementation that posts superseded calls.
   Equal(f.Observe(),NativeTaskFeedback.Following,"foreign rejected result cannot poison owned path");
   Equal(f.Hunt.RunPre(new((nint)999,f.Address)),HookResult.Handled,"Hunt receives bot in argument 1");
   Equal(f.Move.RunPre(new(f.Address,foreign.Handle,1)),HookResult.Handled,"foreign MoveTo is rejected");
   f.BlockAttack=true;Equal(f.Attack.RunPre(new(f.Address,(nint)44)),HookResult.Handled,"host rejects inappropriate attack");
   True(f.Perceived.SequenceEqual([(f.Address,(nint)44,false)]),"blocked Attack preserves the exact native enemy under its original perception guard");
   Equal(f.Attack.RunPre(new(f.Address+8,(nint)45)),HookResult.Continue,"another bot's attack passes through");
   Equal(f.Moves,1,"perception must not replace the leased MoveTo");
   f.Own=false;f.BlockAttack=false;
   Equal(f.Hunt.RunPre(new((nint)999,f.Address)),HookResult.Continue,"native combat releases Hunt");
   Equal(f.Move.RunPre(new(f.Address,foreign.Handle,1)),HookResult.Continue,"native combat releases MoveTo");
   Equal(f.Compute.RunPre(call),HookResult.Continue,"native combat releases ComputePath");
   Equal(f.Attack.RunPre(new(f.Address,(nint)44)),HookResult.Continue,"native combat attack passes");
   Equal(f.Perceived.Count,1,"unowned Attack uses its original perception setter once");
   f.Compute.RunPost(call);f.Own=true;
   Equal(f.Observe(),NativeTaskFeedback.Following,"combat path result is not attributed to search");
   Marshal.WriteIntPtr(f.Address+f.State.CurrentState,0);
   Equal(f.Observe(),NativeTaskFeedback.Interrupted,"foreign state change without failed compute permits rebind");
   True(f.Driver.EnsureMoveTo(f.Bot,f.Goal),"interrupted task can rebind without a cooldown");
   Equal(f.Observe(f.Goal),NativeTaskFeedback.Arrived,"physical arrival finishes task");
   f.Driver.Discard(f.Address);Equal(f.Observe(),NativeTaskFeedback.None,"discard invalidates reused pawn feedback");
   True(!f.Driver.OwnsGoal(f.Bot,f.Goal),"discard clears ownership even with same native goal");
   True(f.Driver.EnsureMoveTo(f.Bot,f.Goal),"new placement using same pawn and goal creates fresh result");
   True(!f.Driver.EnsureMoveTo(f.Bot,new(float.NaN,0,0)),"nonfinite destination never reaches native code");
   Equal(f.Driver.Observe(new(f.Address+8),f.Goal,Vector3.Zero),NativeTaskFeedback.None,"other bot has isolated feedback");
  }
  using(var f=new Fixture(readableEndpoint:true)){
   f.Driver.EnsureMoveTo(f.Bot,f.Goal);var endpoint=new Vector3(40,0,0);f.SetEndpoint(endpoint);
   Equal(f.Observe(),NativeTaskFeedback.Following,"short native endpoint does not abort a still-following path");
   Marshal.WriteIntPtr(f.Address+f.State.CurrentState,0);
   Equal(f.Observe(endpoint),NativeTaskFeedback.Failed,"native state ends at a partial path far from requested goal");
   f.Driver.Dispose();f.Driver.Dispose();
   Equal(f.Hunt.Hooks.Count+f.Move.Hooks.Count+f.Attack.Hooks.Count+f.Compute.Hooks.Count+f.Follow.Hooks.Count,0,"dispose removes all seven hooks exactly once");
   Equal(f.Observe(),NativeTaskFeedback.None,"disposed driver retains no feedback");
  }
  using(var f=new Fixture()){
   f.TrackedEnemy=44;
   f.BlockAttack=true;
   f.SetVisibleTarget(45);
   f.Attack.Invoke(f.Address,(nint)45);
   True(f.Attacks.Count==0&&f.Perceived.Count==0,
    "a different visible enemy cannot overwrite the training target through the deferred perception setter");
   f.BlockAttack=false;
   f.Driver.ResumeAttack(f.Bot,(nint)45);
   Equal(f.Attacks.Count,0,"even a real sighting of a different enemy cannot rearm this training attack");
   f.SetVisibleTarget(44);
   f.Driver.ResumeAttack(f.Bot,(nint)44);
   True(f.Attacks.SequenceEqual([(f.Address,(nint)44)]),"the locked human can enter native combat when really visible");
  }
  using(var f=new Fixture()){
   f.Driver.EnsureMoveTo(f.Bot,f.Goal);f.BlockAttack=true;
   nint target=44;
   f.SetVisibleTarget(target);
   f.Attack.Invoke(f.Address,target);
   True(f.Perceived.SequenceEqual([(f.Address,target,false)])&&f.Attacks.Count==0,
    "a suppressed native Attack preserves only its enemy while the path still owns movement");
   True(f.Driver.Retire(f.Bot),"combat handoff must finish its exact route before replaying Attack");
   True(f.Perceived.SequenceEqual([(f.Address,target,false),(f.Address,target,true)]),
    "Idle retirement restores the exact visible enemy after the native clear");
   f.Own=false;f.BlockAttack=false;
   int normalHookCalls=0;
   f.Attack.Hook(_=>{normalHookCalls++;return HookResult.Continue;},HookMode.Pre);
   f.Driver.ResumeAttack(f.Bot);f.Driver.ResumeAttack(f.Bot);
   True(f.Attacks.SequenceEqual([(f.Address,target)])&&normalHookCalls==1&&f.Perceived.Count==2,
    "the exact original Attack must execute once through the normal hooks after route retirement");
  }
  using(var f=new Fixture()){
   f.Driver.EnsureMoveTo(f.Bot,f.Goal);
   nint target=44;
   f.SetVisibleTarget(target);
   True(f.Driver.Retire(f.Bot),"a visible target can follow native Idle even without a deferred Attack");
   Equal(NativeAttackPerception.VisibleTarget(f.Bot),target,"native retirement retains the already observed exact target");
   f.Own=false;
   int normalHookCalls=0;
   f.Attack.Hook(_=>{normalHookCalls++;return HookResult.Continue;},HookMode.Pre);
   f.Driver.ResumeAttack(f.Bot);
   Equal(f.Attacks.Count,0,"replay without a captured target requires a deferred native Attack");
   f.Driver.ResumeAttack(f.Bot,target);f.Driver.ResumeAttack(f.Bot,target);
   True(f.Attacks.SequenceEqual([(f.Address,target)])&&normalHookCalls==1&&f.Bot.IsAttacking,
    "an explicitly captured visible target starts native Attack once through the normal hooks");
  }
  foreach(nint visible in new nint[]{0,45})using(var f=new Fixture()){
   f.Driver.EnsureMoveTo(f.Bot,f.Goal);f.BlockAttack=true;
   f.Attack.Invoke(f.Address,(nint)44);
   f.SetVisibleTarget(visible);
   f.Own=false;f.BlockAttack=false;f.Driver.ResumeAttack(f.Bot);
   f.Driver.ResumeAttack(f.Bot,(nint)44);
   f.SetVisibleTarget((nint)44);f.Driver.ResumeAttack(f.Bot);
   Equal(f.Attacks.Count,0,"an unseen or changed target must discard the old Attack rather than replay it later");
  }
  using(var f=new Fixture()){
   f.Driver.EnsureMoveTo(f.Bot,f.Goal);f.BlockAttack=true;f.Attack.Invoke(f.Address,(nint)44);
   f.Driver.Discard(f.Address);
   f.SetVisibleTarget((nint)44);
   f.Own=false;f.BlockAttack=false;f.Driver.ResumeAttack(f.Bot);
   Equal(f.Attacks.Count,0,"an ended pawn lifetime must discard a deferred Attack even if its native address is reused");
  }
  using(var f=new Fixture()){
   f.Driver.Dispose();f.Compute.FailInstall=true;
   try{new SmarterNativeTaskDriver(_=>true,(_,_)=>false,new SmarterNativeTaskDriver.Bindings(f.State,f.Path,f.Move,f.Hunt,f.Attack,f.Compute,f.Follow,_=>f.RepathTimestamp,_=>{},(_,_,_)=>{},_=>{}));throw new Exception("expected hook failure");}
   catch(InvalidOperationException){}
   Equal(f.Hunt.Hooks.Count+f.Move.Hooks.Count+f.Attack.Hooks.Count+f.Compute.Hooks.Count+f.Follow.Hooks.Count,0,"partial install rolls back prior hooks");
  }
  Console.WriteLine($"{Count} production driver assertions passed against simulated native memory and hook order; CS2 engine not executed.");
 }
}
`)
    const run = () => spawnSync('dotnet', ['run', '--project', path.join(directory, 'Verify.csproj')], {encoding: 'utf8', timeout: 120_000})
    const result = run()
    assert.equal(result.status, 0, result.stdout + result.stderr)
    t.diagnostic(result.stdout.match(/\d+ production driver assertions passed[^\n]*/)?.[0] ?? result.stdout)
    const driverPath = path.join(directory, 'SmarterNativeTaskDriver.cs')
    const driver = readFileSync(driverPath, 'utf8')
    const normalize = '            NormalizeMeleeChase(hook, bot);\n'
    assert.ok(driver.includes(normalize))
    writeFileSync(driverPath, driver.replace(normalize, ''))
    const rawChase = run()
    assert.notEqual(rawChase.status, 0, 'the old raw airborne chase request must reproduce the wrong destination')
    assert.match(rawChase.stdout + rawChase.stderr, /only verified same-floor chase uses grounded height and live XY/)
  } finally {rmSync(directory, {recursive: true, force: true})}
})
