import { isSimpleAimPolygon } from './aim-geometry.mjs'

export class TrainingAimAi {
  constructor(send) { this.send = send; this.serial = 0; this.probe = null; this.session = null }
  prepare(runtime, map, now) {
    const nonce = `${runtime}_${++this.serial}`
    this.probe = { nonce, runtime, map, phase: 'preparing', until: now + 6 }
    // Native host failures can happen before CSS creates managed log files.
    // Read status only; never late-load or reload plugins in a live world.
    this.send('meta list')
    this.send('css_plugins list')
    if (!this.send(`cs2gg_aim_probe ${nonce} ${map}`)) {
      this.probe.phase = 'failed'
      this.probe.failure = 'send'
    }
    return this.status(runtime, map, now)
  }
  status(runtime, map, now) {
    if (!this.probe || this.probe.runtime !== runtime || this.probe.map !== map)
      return { accepted: false, message: '请重新准备增强 AI' }
    if (this.probe.phase === 'preparing' && now > this.probe.until) {
      this.probe.phase = 'failed'
      this.probe.failure = 'timeout'
    }
    if (this.probe.failure === 'timeout') return { accepted: false, message: '增强 AI 主机未响应，准备已超时；详情见客户端日志' }
    if (this.probe.failure === 'send') return { accepted: false, message: '增强 AI 准备命令发送失败，请重试；详情见客户端日志' }
    if (this.probe.phase === 'failed') return { accepted: false, message: '增强 AI 准备失败，请重试；详情见客户端日志' }
    return { accepted: true, message: this.probe.phase === 'ready' ? 'aim_ai_ready' : 'aim_ai_preparing' }
  }
  ready(runtime, map) { return this.probe?.runtime === runtime && this.probe.map === map && this.probe.phase === 'ready' }
  get failed() { return this.session?.failed === true }
  receive(argument) {
    const match = /^([A-Za-z0-9_-]{1,128}) (ready|running|failed)$/.exec(String(argument).trim())
    if (!match) return false
    const [, nonce, state] = match
    if (nonce === this.probe?.nonce && state !== 'running' && this.probe.phase !== 'failed') this.probe.phase = state
    if (nonce !== this.session?.nonce || state !== 'failed') return false
    this.session.failed = true
    return true
  }
  stageRegions(epoch, areas) {
    if (areas.length > 32 || areas.some(area => !isSimpleAimPolygon(area.vertices))) return false
    // Stage every outline before committing the session. The native side refuses
    // to start if any outline is absent; actors never run with a partial room.
    for (let i = 0; i < areas.length; i++) {
      const xy = areas[i].vertices.flatMap(p => [p.x.toFixed(4), p.y.toFixed(4)]).join(',')
      if (!this.send(`cs2gg_aim_region ${this.probe.nonce} ${epoch} ${i} ${xy}`)) return false
    }
    return true
  }
  start(runtime, map, epoch, player, config) {
    if (!this.ready(runtime, map) || !config.playerSpawn || !Object.values(config.playerSpawn.position).every(Number.isFinite)) return false
    const areas = config.movementAreas ?? []
    if (!this.stageRegions(epoch, areas)) return false
    const previousSession = this.session
    const session = {
      nonce: this.probe.nonce,
      epoch,
      nextActorGeneration: 0,
      failed: false,
      pendingActors: new Map(),
    }
    this.session = session
    if (this.send(`cs2gg_aim_start ${session.nonce} ${epoch} ${map} ${player} ${config.difficulty} ${config.weapon} ${config.playerSpawn.position.x.toFixed(2)} ${config.playerSpawn.position.y.toFixed(2)} ${config.playerSpawn.position.z.toFixed(2)} ${areas.length}`) && !session.failed) return true
    // A rejected replacement cannot clear the previous failure. Keep a new
    // matching failure receipt too, including synchronous command delivery.
    if (!session.failed) this.session = previousSession
    return false
  }
  matches(argument) { return Boolean(this.session && String(argument).trim() === `${this.session.nonce} ${this.session.epoch}`) }
  actor(slot, position, placement) {
    if (!this.session || this.failed || !position || ![position.x, position.y, position.z].every(Number.isFinite)) return false
    // This is called only after a successful placement Teleport. Reused slots,
    // pawn handles and coordinates can still be a new life after respawn.
    const generation = ++this.session.nextActorGeneration
    const command = `cs2gg_aim_actor ${this.session.nonce} ${this.session.epoch} ${slot} ${generation} ${position.x} ${position.y} ${position.z}`
    if (placement) this.session.pendingActors.set(slot, { ...placement, generation, command })
    return this.send(command) || Boolean(placement)
  }
  pendingPawn(slot) { return this.session?.pendingActors.get(slot)?.pawn }
  forgetActor(slot) { this.session?.pendingActors.delete(slot) }
  retryActor(slot, pawn) {
    const pending = this.session?.pendingActors.get(slot)
    if (!pending || this.failed) return false
    if (pending.pawn !== pawn) {
      this.forgetActor(slot)
      return false
    }
    this.send(pending.command)
    return true
  }
  actorBound(argument) {
    const match = /^([A-Za-z0-9_-]{1,128}) ([A-Za-z0-9_-]{1,128}) (\d{1,2}) (\d{1,10})$/.exec(String(argument).trim())
    if (!match || !this.session || this.failed || match[1] !== this.session.nonce || match[2] !== String(this.session.epoch)) return
    const slot = Number(match[3])
    const pending = this.session.pendingActors.get(slot)
    if (!pending || Number(match[4]) !== pending.generation) return
    this.session.pendingActors.delete(slot)
    pending.onBound(pending.generation)
  }
  pause(paused) { if (this.session && !this.failed) this.send(`cs2gg_aim_pause ${this.session.nonce} ${this.session.epoch} ${paused ? 1 : 0}`) }
  stop() {
    if (this.session) this.send(`cs2gg_aim_stop ${this.session.nonce}`)
    this.session = null
  }
}
