import test from 'node:test'
import assert from 'node:assert/strict'
import {mkdtempSync,readFileSync,writeFileSync,rmSync} from 'node:fs'
import {tmpdir} from 'node:os'
import path from 'node:path'
import {spawnSync} from 'node:child_process'
import {fileURLToPath} from 'node:url'

function compileFixture(args) {
  if (process.platform === 'darwin') {
    const sdk = spawnSync('xcrun', ['--show-sdk-path'], { encoding: 'utf8' })
    assert.equal(sdk.status, 0, sdk.stderr)
    args.push('-isysroot', sdk.stdout.trim(), '-isystem', path.join(sdk.stdout.trim(), 'usr/include/c++/v1'))
  }
  const build = spawnSync('clang++', args, { encoding: 'utf8' })
  assert.equal(build.status, 0, build.stdout + build.stderr)
}

test('BotController recovers the native disconnect slot from the clang-cl virtual thunk', t => {
  const compiler = spawnSync('clang++', ['--version'], { encoding: 'utf8' })
  if (compiler.error?.code === 'ENOENT') { t.skip('clang++ required for the native disconnect decoder check'); return }
  const root = mkdtempSync(path.join(tmpdir(), 'cs2gg-disconnect-thunk-'))
  try {
    const patch = readFileSync(new URL('../botcontroller/jump-pulse.patch', import.meta.url), 'utf8')
    const decoder = patch.match(/^\+int ClangVirtualSlot\(const void\* address\)\n[\s\S]*?^\+\}$/m)?.[0]
    assert.ok(decoder)
    assert.match(patch, /_vtbl_index < 0\) this->_vtbl_index = ClangVirtualSlot\(KHook::ExtractMFP\(method\)\)/)
    const source = path.join(root, 'disconnect.cpp')
    const binary = path.join(root, 'disconnect')
    writeFileSync(source, `#include <cassert>
#include <cstdint>
#include <cstring>
${decoder.replace(/^\+/gm, '')}
int main() {
    std::uint8_t thunk[] = { 0x48, 0x8B, 0x01, 0x48, 0x8B, 0x80, 0x80, 0x00, 0x00, 0x00, 0x48, 0xFF, 0xE0 };
    assert(ClangVirtualSlot(thunk) == 16);
    thunk[6] = 0x88;
    assert(ClangVirtualSlot(thunk) == 17);
    thunk[6] = 0x89;
    assert(ClangVirtualSlot(thunk) == -1);
    thunk[6] = 0x88;
    thunk[12] = 0xE1;
    assert(ClangVirtualSlot(thunk) == -1);
    assert(ClangVirtualSlot(nullptr) == -1);
}
`)
    compileFixture(['-std=c++20', source, '-o', binary])
    const run = spawnSync(binary, { encoding: 'utf8' })
    assert.equal(run.status, 0, run.stderr)
  } finally {
    rmSync(root, { recursive: true, force: true })
  }
})

test('pinned native command merger isolates scripted Jump/Duck and releases ownership', t => {
  const compiler=spawnSync('clang++',['--version'],{encoding:'utf8'})
  if(compiler.error?.code==='ENOENT'){t.skip('clang++ required for the native command-merger check');return}
  const root=mkdtempSync(path.join(tmpdir(),'cs2gg-usercmd-native-'))
  try {
    const upstream=readFileSync(new URL('../tests/fixtures/botcontroller-usercmd.inc',import.meta.url),'utf8')
    const hooks=readFileSync(new URL('../tests/fixtures/botcontroller-control-hooks.inc',import.meta.url),'utf8')
    const liveMerger = readFileSync(new URL('../tests/fixtures/botcontroller-usercmd-controls.inc', import.meta.url), 'utf8')
    const managed = readFileSync(new URL('../bridge/PlatformJumpInput.cs', import.meta.url), 'utf8')
    const ownedMovement = managed.match(/const PlayerButtons OwnedMovement\s*=\s*([^;]+);/)?.[1]
    const flightMask = managed.match(/var mask\s*=\s*(OwnedMovement\s*&\s*~held);/)?.[1]
    assert.ok(ownedMovement && flightMask, 'derive the native test masks from the managed jump input')
    const patch=readFileSync(new URL('../botcontroller/jump-pulse.patch',import.meta.url),'utf8')
    const bootstrap=patch.match(/^\+const char\* PrepareBoundCommandHook\(int slot\)\n[\s\S]*?^\+\}$/m)?.[0]
    assert.ok(bootstrap, 'the pinned native patch must contain the live-pawn command bootstrap')
    assert.match(patch, /BindCurrentPawn\(slot, rejection\)[^\n]*\n(?:\+[^\n]*\n)*?\+    if \(const char\* failure = PrepareBoundCommandHook\(slot\)\)/)
    const source=String.raw`
#include <algorithm>
#include <array>
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstdint>
#include <mutex>
#include <optional>
#include <string_view>
#include <vector>
#include <cassert>
#include "JumpPulseCommand.h"
#include "UsercmdHookReadiness.h"
constexpr int kMaxSlots=64;
constexpr uint64_t kInForward=1ULL<<3,kInBack=1ULL<<4,kInMoveLeft=1ULL<<9,kInMoveRight=1ULL<<10;
constexpr uint64_t kMovementButtonMask=kInForward|kInBack|kInMoveLeft|kInMoveRight;
bool g_subtickActive=true;
namespace motion_recorder { bool IsReplaying(int){return false;} bool IsRecording(int){return false;} bool HasAnyReplay(){return false;} bool HasAnyRecording(){return false;} }
struct CInButtonStatePB { uint64_t held=0,pressed=0,released=0;void set_buttonstate1(uint64_t x){held=x;}void set_buttonstate2(uint64_t x){pressed=x;}void set_buttonstate3(uint64_t x){released=x;} };
struct CSubtickMoveStep {
 uint64_t b=0;bool p=false;float f=0,l=0,t=0,yaw=0;
 uint64_t button(){return b;}void set_button(uint64_t x){b=x;}void set_pressed(bool x){p=x;}
 void clear_pressed(){p=false;}float when(){return t;}void set_when(float x){t=x;}
 void set_analog_forward_delta(float x){f=x;}void set_analog_left_delta(float x){l=x;}
 void clear_analog_forward_delta(){f=0;}void clear_analog_left_delta(){l=0;}
};
struct FakeSubtickList: std::vector<CSubtickMoveStep> {
 void SwapElements(int left,int right){std::swap(at(left),at(right));}
};
struct CBaseUserCmdPB {
 CInButtonStatePB b;FakeSubtickList s;float f=0,l=0;
 CInButtonStatePB* mutable_buttons_pb(){return &b;}int subtick_moves_size(){return s.size();}
 CSubtickMoveStep* mutable_subtick_moves(int i){return &s[i];}
 FakeSubtickList* mutable_subtick_moves(){return &s;}
 CSubtickMoveStep* add_subtick_moves(){return &s.emplace_back();}
 void set_forwardmove(float x){f=x;}void set_leftmove(float x){l=x;}
 bool has_viewangles()const{return false;}
 struct ViewAngles { float y()const{return 0;} };
 ViewAngles viewangles()const{return {};}
};
struct PlayerCommand {
 struct {uint64_t m_pButtonStates[3]={};}buttonstates; CBaseUserCmdPB base;
 CBaseUserCmdPB* mutable_base(){return &base;}
 void set_attack1_start_history_index(int){}
 void set_attack2_start_history_index(int){}
};
namespace KHook { enum class Action {Ignore,Supersede}; template<class T>struct Return{Action action;}; }
struct MovementFrame { bool recording=false,replaying=false; }; MovementFrame* FindPhysicsFrame(int){return nullptr;}
namespace pawn_binding { int ServicesToSlot(void* services){return *static_cast<int*>(services);} }
void CaptureUserCommand(int,void*,PlayerCommand*,CBaseUserCmdPB*){} void ApplyReplayUserCommand(int,void*,PlayerCommand*,CBaseUserCmdPB*){}
struct FakeBot {int slot;uint8_t ticked;};
int CCSBotToSlot(void* bot){return static_cast<FakeBot*>(bot)->slot;}
namespace tg {constexpr int g_botAiTickedFlag=sizeof(int);}
void WriteField(void* bot,int offset,uint8_t value){*(static_cast<uint8_t*>(bot)+offset)=value;}
void* g_slotToBot[64]={};std::mutex g_slotToBotMu;
namespace bot_controller_state {std::array<bool,64> locked{};bool GetAll(int slot){return locked[slot];}bool GetAim(int){return false;}bool HasAnyLock(){return std::any_of(locked.begin(),locked.end(),[](bool x){return x;});}}
namespace bound_command {
bool g_installed = false;
cs2bc::input_injector::UsercmdHookReadiness g_commandHook;
int installs = 0;
int liveServices = 0;
namespace pawn_binding { void* ServicesForSlot(int slot) { return slot == 7 ? &liveServices : nullptr; } }
void EnsureVtableHooks(void* services)
{
 assert(services == &liveServices);
 g_commandHook.TryInstall(100, []() -> const char* { ++installs; return nullptr; });
}
`+bootstrap.replace(/^\+/gm,'')+String.raw`
}
`+upstream+hooks+String.raw`
namespace live {
namespace jump_pulse = cs2bc::input_injector::jump_pulse;
struct UsercmdMovement { int64_t id; float forwardMove, leftMove; std::optional<float> sourceYaw; };
struct UsercmdControlState { uint64_t mask = 0, held = 0; };
struct JumpPulse { int64_t id = 0; bool written = false; };
std::array<JumpPulse, kMaxSlots> g_jumpPulses{};
std::array<std::vector<UsercmdInjection>, kMaxSlots> g_usercmdInjections{};
std::array<std::vector<UsercmdSuppression>, kMaxSlots> g_usercmdSuppressions{};
std::array<std::vector<UsercmdMovement>, kMaxSlots> g_usercmdMovements{};
std::array<uint64_t, kMaxSlots> g_controlledButtons{};
std::mutex g_usercmdInjectionMutex;
void RefreshUsercmdWorkSlot(int) {}
`+liveMerger+String.raw`
enum PlayerButton : uint64_t {
 Attack=1, Jump=1ULL<<1, Duck=1ULL<<2, Forward=kInForward, Back=kInBack,
 Left=1ULL<<7, Right=1ULL<<8, Moveleft=kInMoveLeft, Moveright=kInMoveRight,
 Run=1ULL<<12, Speed=1ULL<<16, Walk=1ULL<<17,
};
constexpr uint64_t OwnedMovement = `+ownedMovement.replaceAll('PlayerButtons.', '')+String.raw`;

void TestManagedJumpCommands() {
 const auto apply = [](int slot, uint64_t suppression, uint64_t injection, uint64_t raw, uint64_t previousHeld){
  g_usercmdMovements[slot] = {{1,.45f,-.2f,{}}};
  g_usercmdSuppressions[slot] = {{1,suppression,0,true,false}};
  g_usercmdInjections[slot].clear();
  if (injection != 0) g_usercmdInjections[slot].push_back({1,injection,0,650,UsercmdInjectionPhase::PendingPress});
  PlayerCommand pc;
  pc.buttonstates.m_pButtonStates[0]=raw;
  pc.base.s.push_back({Jump|Back,true,.3f,.5f});
  assert(!ApplyUsercmdControls(slot,pc,pc.base,previousHeld));
  assert(pc.base.b.held == pc.buttonstates.m_pButtonStates[0]);
  return pc;
 };
 constexpr uint64_t native = Jump|Duck|Speed|Back|Moveleft|Attack;
 constexpr uint64_t held = Duck|Walk;
 constexpr uint64_t direction = Forward|Moveright;

 // Reproduce the previous suppression mask in the production merger.
 const auto blocked = apply(1,OwnedMovement|kMovementButtonMask,held,native,0);
 assert(blocked.base.f==0 && blocked.base.l==0 && blocked.base.b.held==Attack);

 const auto ground = apply(2,OwnedMovement,0,native,0);
 assert(ground.base.f==.45f && ground.base.l==-.2f);
 assert(ground.base.b.held==(direction|Attack));
 assert(ground.base.s[0].b==0 && !ground.base.s[0].p && ground.base.s[0].f==0 && ground.base.s[0].l==0);

 // A cleared stance mask permits scripted Duck/Walk while still removing native Jump/Speed.
 const auto flight = apply(2,`+flightMask+String.raw`,held,native,ground.base.b.held);
 assert(flight.base.f==.45f && flight.base.l==-.2f);
 assert(flight.base.b.held==(direction|Attack|held) && flight.base.b.pressed==held);
 assert(flight.base.s[0].b==0 && !flight.base.s[0].p);

 const auto landed = apply(2,OwnedMovement,0,native,flight.base.b.held);
 assert(landed.base.b.held==(direction|Attack));
}
} // namespace live

int main(){
 live::TestManagedJumpCommands();
 // No ProcessMovement callback has run. A bound training pawn can still
 // prepare its command hook, but an unbound pawn cannot install anything.
 using bound_command::PrepareBoundCommandHook;
 assert(std::string_view(PrepareBoundCommandHook(7))=="input_hooks_not_installed");
 bound_command::g_installed=true;
 assert(std::string_view(PrepareBoundCommandHook(5))=="movement_services_mismatch"&&bound_command::installs==0);
 assert(PrepareBoundCommandHook(7)==nullptr&&bound_command::installs==1);
 assert(PrepareBoundCommandHook(7)==nullptr&&bound_command::installs==1);

 constexpr uint64_t Jump=2,Duck=4,Attack=1,Speed=65536,Walk=131072;
 constexpr uint64_t OwnedMovement=Jump|Duck|Speed|Walk|kMovementButtonMask|(1ULL<<7)|(1ULL<<8)|(1ULL<<12);
 auto command=[](){PlayerCommand pc;pc.buttonstates.m_pButtonStates[0]=Jump|Duck|Speed|Walk|Attack;return pc;};
 CBaseUserCmdPB base;auto pc=command();
 // Old integration: adding movement does not remove the AI's jump or crouch.
 auto movement=StartUsercmdMovement(1,.45f,-.2f);
 ApplyUsercmdInjections(1,&pc,&base);ApplyUsercmdMovement(1,&pc,&base);
 assert((pc.buttonstates.m_pButtonStates[0]&(Jump|Duck))==(Jump|Duck));
 auto suppression=StartUsercmdSuppression(1,OwnedMovement);
 base.s.push_back({Jump|Duck,true,1,1});pc=command();
 ApplyUsercmdSuppressions(1,&pc,&base);ApplyUsercmdInjections(1,&pc,&base);ApplyUsercmdMovement(1,&pc,&base);
 assert((pc.buttonstates.m_pButtonStates[0]&(Jump|Duck))==0);
 assert((pc.buttonstates.m_pButtonStates[0]&Attack)==Attack);
 assert((pc.buttonstates.m_pButtonStates[0]&(Speed|Walk))==0);
 assert(base.s[0].b==0&&!base.s[0].p&&base.s[0].f==0&&base.s[0].l==0);
 assert(base.f==.45f && base.l==-.2f);
 auto press=InjectUsercmd(1,Jump,0);pc=command();
 ApplyUsercmdSuppressions(1,&pc,&base);ApplyUsercmdInjections(1,&pc,&base);
 assert((pc.buttonstates.m_pButtonStates[0]&(Jump|Duck))==Jump);
 pc=command();ApplyUsercmdSuppressions(1,&pc,&base);ApplyUsercmdInjections(1,&pc,&base);
 assert((pc.buttonstates.m_pButtonStates[0]&(Jump|Duck))==0);
 auto duck=InjectUsercmd(1,Duck,650);pc=command();
 ApplyUsercmdSuppressions(1,&pc,&base);ApplyUsercmdInjections(1,&pc,&base);
 assert((pc.buttonstates.m_pButtonStates[0]&(Jump|Duck))==Duck);
 CancelUsercmdInjection(1,duck);CancelUsercmdInjection(1,press);
 CancelUsercmdMovement(1,movement);assert(CancelUsercmdSuppression(1,suppression));
 pc=command();ApplyUsercmdSuppressions(1,&pc,&base);ApplyUsercmdInjections(1,&pc,&base);
 // A release edge may clear this command; the following native command is free.
 pc=command();ApplyUsercmdSuppressions(1,&pc,&base);ApplyUsercmdInjections(1,&pc,&base);
 assert((pc.buttonstates.m_pButtonStates[0]&(Jump|Duck))==(Jump|Duck));
 assert(g_usercmdWorkSlots.load()==0);
 // Execute the actual upstream AI and usercmd hooks under the same All lock.
 int slot=4;FakeBot bot{slot,0};
 assert(HookedUpdate(&bot).action==KHook::Action::Ignore);
 bot_controller_state::locked[slot]=true;
 assert(HookedUpdate(&bot).action==KHook::Action::Supersede&&bot.ticked==1);
 assert(HookedUpkeep(&bot).action==KHook::Action::Supersede);
 auto owned=StartUsercmdSuppression(slot,OwnedMovement);
 auto analog=StartUsercmdMovement(slot,.45f,-.2f);
 auto jump=InjectUsercmd(slot,Jump,0);auto raw=command();
 HookedPlayerRunCommand(&slot,&raw);
 assert((raw.buttonstates.m_pButtonStates[0]&(Jump|Duck|Speed|Walk))==Jump);
 assert(raw.base.f==.45f && raw.base.l==-.2f);
 CancelUsercmdInjection(slot,jump);CancelUsercmdMovement(slot,analog);CancelUsercmdSuppression(slot,owned);
 bot_controller_state::locked[slot]=false;
 assert(HookedUpdate(&bot).action==KHook::Action::Ignore);

 // Exercise the production wire writer with existing events on both sides of the pulse.
 CBaseUserCmdPB wire;
 wire.s.push_back({Jump|Attack,true,.2f,0,.25f,3});
 wire.s.push_back({Duck,true,0,.4f,.75f,9});
 uint64_t planes[]{Jump|Attack,Jump|Duck,Attack};
 cs2bc::input_injector::jump_pulse::Write(planes,wire,false,.5f);
 assert(planes[0]==Attack && planes[1]==Duck && planes[2]==(Attack|Jump));
 assert(wire.b.held==planes[0] && wire.b.pressed==planes[1] && wire.b.released==planes[2]);
 assert(wire.s.size()==4);
 assert(wire.s[0].b==Attack && wire.s[0].p && wire.s[0].f==.2f && wire.s[0].yaw==3);
 assert(wire.s[1].b==Jump && wire.s[1].p && wire.s[1].t==.5f);
 assert(wire.s[2].b==Jump && !wire.s[2].p && wire.s[2].t==.5f);
 assert(wire.s[3].b==Duck && wire.s[3].p && wire.s[3].l==.4f && wire.s[3].yaw==9);

 // An already held Jump gets a release-only command before the pulse is eligible.
 CBaseUserCmdPB held;
 uint64_t heldPlanes[]{Jump|Duck,0,Jump};
 cs2bc::input_injector::jump_pulse::Write(heldPlanes,held,true,0);
 assert(heldPlanes[0]==Duck && heldPlanes[1]==Jump && heldPlanes[2]==0);
 assert(held.s.size()==1 && held.s[0].b==Jump && !held.s[0].p && held.s[0].t==0);

 // Test the production yaw conversion against the actual world-space basis.
 auto world=[](float forward,float left,float yaw){
  const float angle=yaw*0.017453292519943295F;
  return std::array{forward*std::cos(angle)-left*std::sin(angle),forward*std::sin(angle)+left*std::cos(angle)};
 };
 float forward=.7f,left=-.25f;
 const auto original=world(forward,left,35);
 cs2bc::input_injector::jump_pulse::RebaseMovement(forward,left,35,125);
 const auto rebased=world(forward,left,125);
 assert(std::abs(original[0]-rebased[0])<.0001f&&std::abs(original[1]-rebased[1])<.0001f);
 assert(std::abs(forward+.25f)<.0001f&&std::abs(left+.7f)<.0001f);

 // A failed first hook install cannot permanently disable traversal input.
 cs2bc::input_injector::UsercmdHookReadiness hook;
 int installs=0;
 const auto install=[&]() -> const char* {
  return ++installs==1 ? "command_hook_install_failed" : nullptr;
 };
 assert(!hook.Ready() && std::string_view(hook.Failure())=="command_hook_not_ready");
 hook.TryInstall(100,install);
 assert(!hook.Ready() && std::string_view(hook.Failure())=="command_hook_install_failed");
 for(int now=101;now<350;++now) hook.TryInstall(now,install);
 assert(installs==1);
 hook.TryInstall(350,install);
 hook.TryInstall(400,install);
 assert(hook.Ready() && installs==2);
 hook.Reset();
 hook.TryInstall(500,[&]() -> const char* {
  hook.TryInstall(500,install);
  return "movement_services_vtable_unavailable";
 });
 assert(!hook.Ready() && installs==2 && std::string_view(hook.Failure())=="movement_services_vtable_unavailable");
 hook.TryInstall(750,install);
 assert(hook.Ready() && installs==3);
}`
    const cpp=path.join(root,'test.cpp'), binary=path.join(root,'test')
    writeFileSync(cpp,source)
    const adapter=fileURLToPath(new URL('../botcontroller/',import.meta.url))
    compileFixture(['-std=c++20','-I',adapter,cpp,'-o',binary])
    const run=spawnSync(binary,[],{encoding:'utf8'})
    assert.equal(run.status,0,run.stdout+run.stderr)
  }finally{rmSync(root,{recursive:true,force:true})}
})
