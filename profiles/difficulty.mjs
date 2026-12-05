// Copyright (c) 2026 CS2GG. AGPL-3.0-only, see ../botcontroller/LICENSE.AGPL3.
// Native BotProfile values. Skill uses the engine's 0..100 database scale.
export const TRAINING_DIFFICULTY_TIERS = [
  {
    Difficulty: 'EASY', Skill: 30, ReactionTime: 0.55, AttackDelay: 0.3,
    AimFocusInitial: 6, AimFocusDecay: 0.5, AimFocusOffsetScale: 0.6, AimfocusInterval: 0.3,
    LookAngleMaxAccelAttacking: 1500, LookAngleStiffnessAttacking: 100, LookAngleDampingAttacking: 25,
  },
  {
    Difficulty: 'NORMAL', Skill: 55, ReactionTime: 0.3, AttackDelay: 0.15,
    AimFocusInitial: 3, AimFocusDecay: 0.5, AimFocusOffsetScale: 0.3, AimfocusInterval: 0.15,
    LookAngleMaxAccelAttacking: 3000, LookAngleStiffnessAttacking: 250, LookAngleDampingAttacking: 35,
  },
  {
    Difficulty: 'HARD', Skill: 80, ReactionTime: 0.18, AttackDelay: 0.05,
    AimFocusInitial: 1, AimFocusDecay: 0.5, AimFocusOffsetScale: 0.1, AimfocusInterval: 0.08,
    LookAngleMaxAccelAttacking: 5000, LookAngleStiffnessAttacking: 400, LookAngleDampingAttacking: 40,
  },
  {
    // Retain the upstream Pro aim response and remove the added aim error.
    Difficulty: 'EXPERT', Skill: 100, ReactionTime: 0, AttackDelay: 0,
    AimFocusInitial: 0, AimFocusDecay: 0.001, AimFocusOffsetScale: 0, AimfocusInterval: 0,
    LookAngleMaxAccelAttacking: 7000, LookAngleStiffnessAttacking: 2000, LookAngleDampingAttacking: 40,
  },
]

export const TRAINING_DIFFICULTY_PROFILE_PATHS = [
  'overrides/botprofile.vpk',
  'overrides/Low/botprofile.vpk',
  'overrides/Medium/botprofile.vpk',
  'overrides/High/botprofile.vpk',
]

export function stratifyTrainingBotProfiles(source) {
  let profileCount = 0
  let individualProfile = false
  const controlledFields = new Set(TRAINING_DIFFICULTY_TIERS.flatMap(tier => Object.keys(tier).map(key => key.toLowerCase())))
  const lines = source.split(/\r?\n/)
  const output = ['// CS2GG Training assigns one native difficulty tier to each named profile.']
  for (const line of lines) {
    // Individual profiles inherit one or more templates, followed by a name.
    if (/^\s*[A-Za-z]\w*(?:\+[A-Za-z]\w*)*\s+"[^"\r\n]+"\s*(?:\/\/.*)?$/.test(line)) {
      if (individualProfile) throw new Error('BOT 档案缺少 End')
      individualProfile = true
    }
    if (individualProfile && /^\s*End\s*(?:\/\/.*)?$/i.test(line)) {
      // Each controlled field has exactly one source: the named profile.
      // Do not depend on duplicate-key precedence or inherited difficulty flags.
      const tier = TRAINING_DIFFICULTY_TIERS[profileCount % TRAINING_DIFFICULTY_TIERS.length]
      for (const [key, value] of Object.entries(tier)) output.push(`\t${key} = ${value}`)
      profileCount++
      individualProfile = false
    }
    const assignment = /^\s*(\w+)\s*=/.exec(line)
    if (assignment && controlledFields.has(assignment[1].toLowerCase())) continue
    output.push(line)
  }
  if (individualProfile || profileCount < TRAINING_DIFFICULTY_TIERS.length) throw new Error('BOT 难度档案不完整')
  return output.join('\n')
}

function crc32(bytes) {
  let crc = 0xffffffff
  for (const byte of bytes) {
    crc ^= byte
    for (let bit = 0; bit < 8; bit++) crc = (crc >>> 1) ^ ((crc & 1) ? 0xedb88320 : 0)
  }
  return (crc ^ 0xffffffff) >>> 0
}

// The locked upstream archive embeds all three files with zero preload bytes.
// Reuse its tree and scripts, then write a deterministic embedded VPK v1.
export function readTrainingProfileVpk(archive) {
  if (archive.length < 12 || archive.readUInt32LE(0) !== 0x55aa1234) throw new Error('BOT VPK 标识无效')
  const version = archive.readUInt32LE(4)
  if (version !== 1 && version !== 2) throw new Error('BOT VPK 版本无效')
  const headerLength = version === 1 ? 12 : 28
  const treeLength = archive.readUInt32LE(8)
  const dataStart = headerLength + treeLength
  if (dataStart > archive.length) throw new Error('BOT VPK 目录不完整')
  const tree = Buffer.from(archive.subarray(headerLength, dataStart))
  let cursor = 0
  const string = () => {
    const end = tree.indexOf(0, cursor)
    if (end < cursor) throw new Error('BOT VPK 目录字符串无效')
    const value = tree.subarray(cursor, end).toString('utf8')
    cursor = end + 1
    return value
  }
  const entries = []
  for (let extension = string(); extension; extension = string()) {
    for (let directory = string(); directory; directory = string()) {
      for (let name = string(); name; name = string()) {
        if (cursor + 18 > tree.length || tree.readUInt16LE(cursor + 4) !== 0 ||
          tree.readUInt16LE(cursor + 6) !== 0x7fff || tree.readUInt16LE(cursor + 16) !== 0xffff)
          throw new Error('BOT VPK 必须使用内嵌资源')
        const start = dataStart + tree.readUInt32LE(cursor + 8)
        const end = start + tree.readUInt32LE(cursor + 12)
        if (end > archive.length) throw new Error('BOT VPK 资源不完整')
        const payload = archive.subarray(start, end)
        if (crc32(payload) !== tree.readUInt32LE(cursor)) throw new Error('BOT VPK 资源 CRC 无效')
        entries.push({ path: `${directory === ' ' ? '' : directory + '/'}${name}.${extension}`, metadata: cursor, payload })
        cursor += 18
      }
    }
  }
  return { tree, entries }
}

export function buildTrainingDifficultyProfile(archive) {
  const { tree, entries } = readTrainingProfileVpk(archive)
  const profiles = entries.filter(entry => entry.path === 'botprofile.db')
  if (profiles.length !== 1) throw new Error('BOT VPK 必须包含唯一 botprofile.db')
  profiles[0].payload = Buffer.from(stratifyTrainingBotProfiles(profiles[0].payload.toString('utf8')))
  let offset = 0
  for (const entry of entries) {
    tree.writeUInt32LE(crc32(entry.payload), entry.metadata)
    tree.writeUInt32LE(offset, entry.metadata + 8)
    tree.writeUInt32LE(entry.payload.length, entry.metadata + 12)
    offset += entry.payload.length
  }
  const header = Buffer.alloc(12)
  header.writeUInt32LE(0x55aa1234)
  header.writeUInt32LE(1, 4)
  header.writeUInt32LE(tree.length, 8)
  return Buffer.concat([header, tree, ...entries.map(entry => entry.payload)])
}
