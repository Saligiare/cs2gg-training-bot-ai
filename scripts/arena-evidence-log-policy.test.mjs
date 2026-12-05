import assert from 'node:assert/strict';
import { mkdtemp, readFile, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { spawnSync } from 'node:child_process';

// Compile the actual pure policy nested in the production partial. Engine
// reporting stays outside this test; no synthetic observations become CS2 proof.
const training = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const source = await readFile(path.join(training, 'smarter/BotState.ArenaDiagnostics.cs'), 'utf8');
const start = source.indexOf('private sealed class ArenaLogPublication');
assert.ok(start >= 0, 'production publication policy exists');
let end = source.indexOf('{', start), depth = 1;
for (end++; end < source.length && depth > 0; end++) {
  if (source[end] === '{') depth++;
  if (source[end] === '}') depth--;
}
assert.equal(depth, 0, 'complete production policy body extracted');
const temporary = await mkdtemp(path.join(tmpdir(), 'cs2gg-arena-log-policy-'));
await writeFile(path.join(temporary, 'Policy.cs'), 'using System.Numerics;\n' + source.slice(start, end).replace('private sealed class', 'internal sealed class'));
await writeFile(path.join(temporary, 'TrainingAiEvidence.cs'), await readFile(path.join(training, 'bridge/TrainingAiEvidence.cs')));
await writeFile(path.join(temporary, 'Policy.csproj'), `<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup></Project>`);
await writeFile(path.join(temporary, 'Program.cs'), `
using CS2GGTrainingAim;
static void Check(bool value,string message) { if(!value)throw new Exception(message); }
var policy = new ArenaLogPublication();
Check(!policy.ShouldInspect((0,0,0,true),false,false),"idle activation does not build a report");
for(int i=0;i<10000;i++)Check(!policy.ShouldInspect((0,0,0,true),false,false),"unchanged idle ticks never build or serialize a report");
Check(policy.ShouldInspect((0,4,0,true),true,false),"a new native failure transition checks one report");
Check(policy.ShouldPublish(false,["native_path_failed"]),"a new actual failure reason emits once");
for(int i=0;i<10000;i++)Check(!policy.ShouldInspect((0,4,0,true),true,false),"unchanged failure ticks never rebuild reports");
Check(policy.ShouldInspect((1,4,0,true),true,false) && !policy.ShouldPublish(false,["native_path_failed"]),
 "another phase with the same failure must not duplicate its log");
Check(policy.ShouldPublish(false,["native_path_failed","jump_missed"]) &&
 !policy.ShouldPublish(false,["native_path_failed","jump_missed"]),"a second new failure emits exactly once");
Check(policy.ShouldPublish(false,["jump_missed"],"approach_suppression","command_hook_not_ready") &&
 !policy.ShouldPublish(false,["jump_missed"],"approach_suppression","command_hook_not_ready") &&
 policy.ShouldPublish(false,["jump_missed"],"approach_suppression","pawn_owner_mismatch"),
 "different native rejection reasons survive while identical retries stay quiet");

var pending = new ArenaLogPublication();
Check(pending.ShouldInspect((2,0,2,true),true,false) && !pending.ShouldPublish(false,[]),
 "accepted jump/validation transitions alone never publish success or pending spam");
pending.ArmAttack();
Check(!pending.ShouldInspect((3,0,0,false),false,false),"weapon event waits for actual grounded native combat");
Check(pending.ShouldInspect((3,0,0,true),false,true) && !pending.ShouldPublish(false,[]),
 "an incomplete chain is inspected once after the event but never logged as passed");
Check(!pending.ShouldInspect((3,0,0,true),false,true),"consumed event does not cause per-tick report work");

var passed = new ArenaLogPublication(); passed.ArmAttack();
Check(passed.ShouldInspect((3,0,0,true),false,true) && passed.ShouldPublish(true,[]),
 "the first complete actual chain emits a success summary");
passed.ArmAttack();
Check(passed.ShouldInspect((3,0,0,true),false,true) && !passed.ShouldPublish(true,[]),
 "repeated weapon events do not spam an already reported pass");
Check(passed.ShouldPublish(false,["jump_missed"]),"a new failure is still reported after an earlier pass");
var nextLife = new ArenaLogPublication();
Check(!nextLife.ShouldPublish(false,[]) && nextLife.ShouldPublish(true,[]),"a new scope/pawn gets independent deduplication state");

var trace = new ArenaLogPublication();
var still = (0,0,0,true,false,false);
var sighted = (0,0,0,true,true,false);
Check(trace.ShouldTrace(0,still) && !trace.ShouldTrace(15,sighted) && trace.ShouldTrace(16,sighted),
 "phase and sight transitions have a minimum 16 tick sample interval");
Check(!trace.ShouldTrace(207,sighted) && trace.ShouldTrace(208,sighted),
 "steady movement samples at most once per 192 ticks");
Check(!trace.ShouldTrace(223,sighted,new(20,0,0)) && trace.ShouldTrace(224,sighted,new(20,0,0)) &&
 !trace.ShouldTrace(240,sighted,new(20,0,0)),"changed goals are traceable within the existing rate limit");
Check(trace.ShouldTraceMeleeGoal(208) && !trace.ShouldTraceMeleeGoal(271) && trace.ShouldTraceMeleeGoal(272),
 "native chase corrections are sampled at most once per 64 ticks");

var directory = Directory.CreateTempSubdirectory("cs2gg-managed-ai-evidence-");
try
{
    Environment.SetEnvironmentVariable("CS2GG_TRAINING_AI_WRITE_PATH", directory.FullName);
    var path = Path.Combine(directory.FullName, "cs2gg-aim-runtime.log");
    File.WriteAllText(path, "prior process evidence");
    TrainingAiEvidence.Reset();
    TrainingAiEvidence.Write("slot=4\\ngeneration=6");
    var lines = File.ReadAllLines(path);
    Check(lines.Length == 2 && lines[0].EndsWith("aim.ai.evidence.started") &&
        lines[1].EndsWith("slot=4 generation=6"), "managed Tools writes current per-life evidence independently of CSS sinks");
    var recent = new string('x', 200) + " previous ingress trace";
    File.WriteAllLines(path, Enumerable.Repeat(recent, 1500));
    TrainingAiEvidence.Write("slot=4 generation=7");
    var rotated = File.ReadAllLines(path);
    Check(new FileInfo(path).Length <= 256 * 1024 && rotated.Length > 2 &&
        rotated[0] == recent && rotated[^1].EndsWith("slot=4 generation=7"),
        "log rollover preserves recent whole lines and the new event within the size limit");
}
finally { directory.Delete(recursive: true); }
Console.WriteLine("Arena evidence log policy passed: zero idle/repeated-failure report work, event gating, no pending/accepted-input success, and per-life pass/new-failure deduplication. No CS2 engine ran.");
`);
const run = spawnSync('dotnet', ['run', '--project', path.join(temporary, 'Policy.csproj')], { encoding: 'utf8' });
process.stdout.write(run.stdout);
process.stderr.write(run.stderr);
assert.equal(run.status, 0, 'production evidence publication policy checks passed');
