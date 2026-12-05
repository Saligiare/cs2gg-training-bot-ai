import assert from 'node:assert/strict'
import test from 'node:test'
import { buildTrainingDifficultyProfile, readTrainingProfileVpk, stratifyTrainingBotProfiles, TRAINING_DIFFICULTY_TIERS } from '../profiles/difficulty.mjs'

const source = `Default
  Skill = 100
  ReactionTime = 0
End
Template Pro
  Difficulty = EASY+NORMAL+HARD+EXPERT
  Skill = 100
  ReactionTime = 0
  AimFocusOffsetScale = 0
End
Template Rank
  Difficulty = EASY+NORMAL+HARD+EXPERT
  Skill = 49
  ReactionTime = 0.2
  AimFocusOffsetScale = 0.2
End
${Array.from({ length: 8 }, (_, index) => `${index % 2 === 0 ? 'Pro' : 'Rank'} "Player ${index}"
  VoicePitch = ${90 + index}
  Skill = ${index % 2 === 0 ? 100 : 49}
  ReactionTime = ${index % 2 === 0 ? 0 : 0.2}
  LookAngleStiffnessAttacking = 3000
End`).join('\n')}
`

function values(body) {
  return Object.fromEntries([...body.matchAll(/^\s*(\w+)\s*=\s*([^\r\n]+)/gm)].map(([, key, value]) => [key, value.trim()]))
}

test('each named profile owns one tier without inherited or repeated difficulty and aim fields', () => {
  const result = stratifyTrainingBotProfiles(source)
  const controlled = new Set(Object.keys(TRAINING_DIFFICULTY_TIERS[0]).map(key => key.toLowerCase()))
  const inherited = result.slice(0, result.indexOf('Pro "Player 0"'))
  for (const [, key] of inherited.matchAll(/^\s*(\w+)\s*=/gm))
    assert.equal(controlled.has(key.toLowerCase()), false, `inherited ${key} would reintroduce native parser ambiguity`)
  const profiles = [...result.matchAll(/^(?:Pro|Rank) "(Player \d+)"\n([\s\S]*?)^End/gm)]
  assert.equal(profiles.length, 8)
  const tiers = ['EASY', 'NORMAL', 'HARD', 'EXPERT']
  const skills = [30, 55, 80, 100]
  const reactions = [0.55, 0.3, 0.18, 0]
  const attackDelays = [0.3, 0.15, 0.05, 0]
  const initialError = [6, 3, 1, 0]
  const focusDecay = [0.5, 0.5, 0.5, 0.001]
  const trackingError = [0.6, 0.3, 0.1, 0]
  const focusIntervals = [0.3, 0.15, 0.08, 0]
  const aimAcceleration = [1500, 3000, 5000, 7000]
  const aimStiffness = [100, 250, 400, 2000]
  const aimDamping = [25, 35, 40, 40]
  for (const [index, [, name, body]] of profiles.entries()) {
    const fields = [...body.matchAll(/^\s*(\w+)\s*=/gm)].map(([, key]) => key.toLowerCase())
    for (const key of controlled)
      assert.equal(fields.filter(field => field === key).length, 1, `${name}: ${key} must have a single assignment`)
    const profile = values(body)
    assert.equal(name, `Player ${index}`)
    assert.equal(profile.VoicePitch, String(90 + index))
    assert.equal(profile.Difficulty, tiers[index % 4])
    assert.equal(Number(profile.Skill), skills[index % 4])
    assert.equal(Number(profile.ReactionTime), reactions[index % 4])
    assert.equal(Number(profile.AttackDelay), attackDelays[index % 4])
    assert.equal(Number(profile.AimFocusInitial), initialError[index % 4])
    assert.equal(Number(profile.AimFocusDecay), focusDecay[index % 4])
    assert.equal(Number(profile.AimFocusOffsetScale), trackingError[index % 4])
    assert.equal(Number(profile.AimfocusInterval), focusIntervals[index % 4])
    assert.equal(Number(profile.LookAngleMaxAccelAttacking), aimAcceleration[index % 4])
    assert.equal(Number(profile.LookAngleStiffnessAttacking), aimStiffness[index % 4])
    assert.equal(Number(profile.LookAngleDampingAttacking), aimDamping[index % 4])
  }
  assert.throws(() => stratifyTrainingBotProfiles('Pro "missing End"'), /不完整/)
})

test('removing owned fields is case insensitive and preserves personality, skin and repeated weapon preferences', () => {
  const decorated = source.replace('Skill = 100', 'sKiLl = 100')
    .replace('  VoicePitch = 90', '  difficulty = EASY+NORMAL+HARD+EXPERT\n  skill = 49\n  Skin = 3\n  WeaponPreference = awp\n  WeaponPreference = ak47\n  VoicePitch = 90')
  const result = stratifyTrainingBotProfiles(decorated)
  assert.doesNotMatch(result, /^\s*(?:sKiLl|difficulty|skill)\s*=/gm)
  assert.match(result, /^Pro "Player 0"\n  Skin = 3\n  WeaponPreference = awp\n  WeaponPreference = ak47\n  VoicePitch = 90/m)
  // All source lines except our controlled fields are byte-for-byte preserved.
  const controlled = new Set(Object.keys(TRAINING_DIFFICULTY_TIERS[0]).map(key => key.toLowerCase()))
  const unowned = text => text.split('\n').filter(line => {
    const assignment = /^\s*(\w+)\s*=/.exec(line)
    return !assignment || !controlled.has(assignment[1].toLowerCase())
  }).join('\n')
  assert.equal(unowned(result).split('\n').slice(1).join('\n'), unowned(decorated))
})

function fixtureVpk(text) {
  const payload = Buffer.from(text)
  let crc = 0xffffffff
  for (const byte of payload) {
    crc ^= byte
    for (let bit = 0; bit < 8; bit++) crc = (crc >>> 1) ^ ((crc & 1) ? 0xedb88320 : 0)
  }
  const entry = Buffer.alloc(18)
  entry.writeUInt32LE((crc ^ 0xffffffff) >>> 0)
  entry.writeUInt16LE(0x7fff, 6)
  entry.writeUInt32LE(payload.length, 12)
  entry.writeUInt16LE(0xffff, 16)
  const tree = Buffer.concat([Buffer.from('db\0 \0botprofile\0'), entry, Buffer.alloc(3)])
  const header = Buffer.alloc(12)
  header.writeUInt32LE(0x55aa1234)
  header.writeUInt32LE(1, 4)
  header.writeUInt32LE(tree.length, 8)
  return Buffer.concat([header, tree, payload])
}

test('the generated native VPK is deterministic with valid offsets, length and file CRC', () => {
  const original = fixtureVpk(source)
  const generated = buildTrainingDifficultyProfile(original)
  assert.deepEqual(generated, buildTrainingDifficultyProfile(original))
  const { entries } = readTrainingProfileVpk(generated)
  assert.equal(entries.length, 1)
  assert.equal(entries[0].path, 'botprofile.db')
  assert.equal(entries[0].payload.toString(), stratifyTrainingBotProfiles(source))
  const corrupt = Buffer.from(generated)
  corrupt[corrupt.length - 1] ^= 1
  assert.throws(() => readTrainingProfileVpk(corrupt), /CRC/)
})
