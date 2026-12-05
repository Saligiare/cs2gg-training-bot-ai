import assert from 'node:assert/strict'
import test from 'node:test'
import { TrainingAimAi } from '../integration/TrainingAimAi.mjs'

test('only current runtime/map readiness enables a session and controls its registered actors', () => {
  const commands=[], ai=new TrainingAimAi(command=>{commands.push(command);return true})
  assert.deepEqual(commands,[],'constructing the regular runtime must not load enhanced native hooks')
  assert.equal(ai.prepare('runtime1','de_mirage',0).message,'aim_ai_preparing')
  assert.deepEqual(commands,['meta list','css_plugins list','cs2gg_aim_probe runtime1_1 de_mirage'],'capture host status without loading plugins into a live world')
  assert.equal(ai.start('runtime1','de_mirage',3,0,{weapon:'knife',difficulty:1,playerSpawn:{position:{x:10,y:-20,z:30},yaw:90}}),false)
  ai.receive('old_nonce ready'); assert.equal(ai.ready('runtime1','de_mirage'),false)
  const nonce=commands.find(command=>command.startsWith('cs2gg_aim_probe ')).split(' ')[1]; ai.receive(`${nonce} ready`)
  assert.equal(ai.ready('runtime1','de_dust2'),false)
  assert.equal(ai.start('runtime1','de_mirage',3,0,{weapon:'knife',difficulty:1,playerSpawn:{position:{x:10,y:-20,z:30},yaw:90}}),true)
  ai.actor(2,{x:25,y:-35,z:40}); ai.pause(true); ai.pause(false)
  assert.ok(commands.includes(`cs2gg_aim_start ${nonce} 3 de_mirage 0 1 knife 10.00 -20.00 30.00 0`))
  assert.ok(commands.includes(`cs2gg_aim_actor ${nonce} 3 2 1 25 -35 40`))
  assert.ok(commands.includes(`cs2gg_aim_pause ${nonce} 3 1`))
  assert.equal(ai.receive('old_nonce failed'),false)
  assert.equal(ai.receive(`${nonce} failed`),true)
  ai.stop(); const count=commands.length; ai.actor(3,{x:25,y:-35,z:40}); assert.equal(commands.length,count)
  assert.equal(commands.at(-1),`cs2gg_aim_stop ${nonce}`)
  ai.prepare('runtime1','de_mirage',1)
  assert.equal(commands.filter(command=>command.startsWith('meta load ')).length,0,'entering or retrying a live map never late-loads the native framework')
})
test('a missing or failed enhancement never silently becomes a native-only session', () => {
  const ai=new TrainingAimAi(()=>true)
  ai.prepare('r','de_mirage',0)
  assert.equal(ai.status('r','de_mirage',7).accepted,false)
  assert.equal(ai.start('r','de_mirage',1,0,{weapon:'rifle',difficulty:3}),false)
  ai.prepare('r','de_mirage',8); ai.receive('r_2 ready')
  ai.prepare('r','de_mirage',9); ai.receive('r_2 ready')
  assert.equal(ai.ready('r','de_mirage'),false,'a previous preparation cannot enable the new one')
  const unavailable=new TrainingAimAi(()=>false)
  assert.equal(unavailable.prepare('r','de_mirage',0).accepted,false)
})
test('a probe timeout stays failed when a late receipt arrives and requires a new preparation', () => {
  const ai=new TrainingAimAi(()=>true)
  ai.prepare('r','de_mirage',0)
  assert.match(ai.status('r','de_mirage',7).message,/主机未响应.*超时/)
  ai.receive('r_1 ready')
  assert.equal(ai.ready('r','de_mirage'),false)
  ai.prepare('r','de_mirage',8);ai.receive('r_2 ready')
  assert.equal(ai.ready('r','de_mirage'),true)
})

test('all region vertices are staged before start and a partial transfer never starts actors', () => {
  const config = {weapon:'knife',difficulty:3,playerSpawn:{position:{x:10,y:10,z:0}},movementAreas:[
    {vertices:[{x:0,y:0,z:0},{x:100,y:0,z:0},{x:0,y:100,z:0}]},
    {vertices:[{x:200,y:0,z:50},{x:300,y:0,z:50},{x:200,y:100,z:50}]},
  ]}
  const commands = [], ai = new TrainingAimAi(c=>{commands.push(c);return true})
  ai.prepare('r','de_mirage',0);ai.receive('r_1 ready')
  assert.equal(ai.start('r','de_mirage',1,0,config),true)
  assert.deepEqual(commands.slice(3,5),[
    'cs2gg_aim_region r_1 1 0 0.0000,0.0000,100.0000,0.0000,0.0000,100.0000',
    'cs2gg_aim_region r_1 1 1 200.0000,0.0000,300.0000,0.0000,200.0000,100.0000',
  ])
  assert.match(commands[5],/^cs2gg_aim_start .* 2$/)
  const failedCommands = [], failed = new TrainingAimAi(c=>{failedCommands.push(c);return !c.startsWith('cs2gg_aim_region r_1 2 1 ')})
  failed.prepare('r','de_mirage',0);failed.receive('r_1 ready')
  assert.equal(failed.start('r','de_mirage',2,0,config),false)
  failed.actor(2,{x:10,y:10,z:0})
  assert.equal(failedCommands.some(c=>/^cs2gg_aim_(start|actor) /.test(c)),false)
})

test('every actual placement starts a new actor life even when a respawn reuses its slot and position', () => {
  const commands = []
  const ai = new TrainingAimAi(command => { commands.push(command); return true })
  const config = { weapon: 'knife', difficulty: 3, playerSpawn: { position: { x: 0, y: 0, z: 0 } } }
  const placed = { x: 123.456789, y: -987.654321, z: 64.03125 }
  ai.prepare('r', 'de_mirage', 0)
  ai.receive('r_1 ready')
  ai.start('r', 'de_mirage', 10, 0, config)

  ai.actor(2, placed)
  ai.pause(true)
  ai.pause(false)
  ai.actor(3, { x: 4, y: 5, z: 6 })
  // The placement callback runs again after the killed bot has been teleported.
  // Slot, pawn handle and position can all be reused; none identifies the life.
  ai.actor(2, placed)
  assert.deepEqual(commands.filter(command => command.startsWith('cs2gg_aim_actor ')), [
    'cs2gg_aim_actor r_1 10 2 1 123.456789 -987.654321 64.03125',
    'cs2gg_aim_actor r_1 10 3 2 4 5 6',
    'cs2gg_aim_actor r_1 10 2 3 123.456789 -987.654321 64.03125',
  ])

  ai.stop()
  ai.start('r', 'de_mirage', 11, 0, config)
  ai.actor(2, placed)
  assert.equal(commands.at(-1), 'cs2gg_aim_actor r_1 11 2 1 123.456789 -987.654321 64.03125')
})

test('invalid placement positions cannot publish or consume an actor generation', () => {
  const commands = []
  const ai = new TrainingAimAi(command => { commands.push(command); return true })
  ai.prepare('r', 'de_mirage', 0)
  ai.receive('r_1 ready')
  ai.start('r', 'de_mirage', 10, 0, {
    weapon: 'knife', difficulty: 3, playerSpawn: { position: { x: 0, y: 0, z: 0 } },
  })
  for (const position of [undefined, null, {}, { x: 1, y: 2 }, { x: NaN, y: 0, z: 0 }, { x: 0, y: Infinity, z: 0 }, { x: 0, y: 0, z: -Infinity }])
    ai.actor(2, position)
  assert.equal(commands.some(command => command.startsWith('cs2gg_aim_actor ')), false)
  ai.actor(2, { x: 1, y: 2, z: 3 })
  assert.equal(commands.at(-1), 'cs2gg_aim_actor r_1 10 2 1 1 2 3')
})

test('a matching runtime failure survives an unsuccessful replacement commit', () => {
  let rejectStart = false
  const ai = new TrainingAimAi(command => !(rejectStart && command.startsWith('cs2gg_aim_start ')))
  const config = { weapon: 'knife', difficulty: 3, playerSpawn: { position: { x: 0, y: 0, z: 0 } } }
  ai.prepare('r', 'de_mirage', 0); ai.receive('r_1 ready')
  assert.equal(ai.start('r', 'de_mirage', 1, 0, config), true)
  assert.equal(ai.receive('old failed'), false)
  assert.equal(ai.failed, false)
  assert.equal(ai.receive('r_1 failed'), true)
  assert.equal(ai.failed, true)
  ai.prepare('r', 'de_mirage', 5); ai.receive('r_2 ready')
  rejectStart = true
  assert.equal(ai.start('r', 'de_mirage', 2, 0, config), false)
  assert.equal(ai.failed, true)
  rejectStart = false
  assert.equal(ai.start('r', 'de_mirage', 2, 0, config), true)
  assert.equal(ai.failed, false)
})
