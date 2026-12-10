/**
 * dsh-mouse — 桌面级鼠标控制（Windows）
 *
 * 设计要点：
 * - 默认「未上膛」：任何会动鼠标的工具都拒绝执行，必须先 mouse_arm；
 *   arm 默认还要过一次人工审批，所以「我说开始用你再动鼠标」是硬约束，不是提示词约束。
 * - 真正的注入在常驻 helper（helper/MouseCore.exe，C# 编译）里做：
 *   拖拽整条路径在 helper 内跑完，只付一次进程往返；panic 热键也活在 helper 里，
 *   DSH 挂掉也能停。
 * - 坐标一律物理像素（helper 已声明 per-monitor DPI aware）。
 * - 审计日志：~/.dsh/mouse/audit-YYYY-MM-DD.jsonl
 */

import { spawn } from 'node:child_process'
import { existsSync, mkdirSync, appendFileSync, readFileSync, writeFileSync } from 'node:fs'
import { randomBytes } from 'node:crypto'
import net from 'node:net'
import path from 'node:path'
import os from 'node:os'
import { fileURLToPath } from 'node:url'

const HERE = path.dirname(fileURLToPath(import.meta.url))
const HELPER = path.join(HERE, 'helper', 'MouseCore.exe')

export const name = 'dsh-mouse'
export const inject = ['tools']

const ARM_MINUTES_DEFAULT = 5
const ARM_MINUTES_MAX = 60

// ---------------------------------------------------------------- helper

class MouseCore {
  constructor({ exePath, port, tokenFile, autoElevate }) {
    this.exePath = exePath
    this.port = port
    this.tokenFile = tokenFile
    this.autoElevate = autoElevate !== false
    this.sock = null
    this.seq = 0
    this.pending = new Map()
    this.buffer = ''
    this.connecting = null
    this.lastEvent = null
  }

  async ensure() {
    if (this.sock !== null) return
    if (this.connecting !== null) return this.connecting
    this.connecting = this.openChannel().finally(() => { this.connecting = null })
    return this.connecting
  }

  async openChannel() {
    if (await this.tryConnect()) return
    if (!existsSync(this.exePath)) {
      throw Object.assign(new Error(`helper 不存在：${this.exePath}`), { code: 'helper-missing' })
    }
    if (!this.autoElevate) {
      throw Object.assign(new Error(
        `鼠标助手未运行：请双击 ${path.join(HERE, '启动鼠标助手.cmd')} 启动一次（它会常驻，之后不用再点），然后重试本轮操作。`,
      ), { code: 'helper-not-running' })
    }
    // 插件宿主跑在低完整性沙箱里，直接 spawn 出来的 helper 同样是低完整性，
    // SendInput 会被 UIPI 静默丢弃。用 runas 拉起后 helper 跑在高完整性，
    // 才能真正向普通窗口（以及以管理员运行的 DSH 自己）注入输入。
    this.launchElevated()
    for (let i = 0; i < 48; i += 1) {
      await sleep(250)
      if (await this.tryConnect()) return
    }
    throw Object.assign(new Error('helper 未启动：UAC 可能被取消，或端口被占用。'), { code: 'helper-not-running' })
  }

  launchElevated() {
    const args = `--serve ${this.port} --token-file "${this.tokenFile}"`
    const script = `Start-Process -FilePath '${this.exePath}' -ArgumentList '${args}' -Verb RunAs`
    try {
      const child = spawn('powershell.exe', ['-NoProfile', '-WindowStyle', 'Hidden', '-Command', script], {
        detached: true,
        stdio: 'ignore',
        windowsHide: true,
      })
      child.unref()
    } catch { /* 失败时由调用方报 helper-not-running */ }
  }

  tryConnect() {
    return new Promise((resolve) => {
      const token = this.readToken()
      let settled = false
      const done = (value) => { if (!settled) { settled = true; resolve(value) } }

      const sock = net.connect({ host: '127.0.0.1', port: this.port })
      const timer = setTimeout(() => { try { sock.destroy() } catch { /* ignore */ } done(false) }, 1200)
      sock.once('error', () => { clearTimeout(timer); done(false) })
      sock.once('connect', () => {
        clearTimeout(timer)
        sock.write(`HELLO ${token}\n`)
        let buffer = ''
        const onData = (chunk) => {
          buffer += chunk.toString('utf8')
          const index = buffer.indexOf('\n')
          if (index < 0) return
          const line = buffer.slice(0, index).trim()
          buffer = buffer.slice(index + 1)
          sock.off('data', onData)
          if (!line.startsWith('0 ok')) { try { sock.destroy() } catch { /* ignore */ } done(false); return }
          this.sock = sock
          this.attach(sock, buffer)
          done(true)
        }
        sock.on('data', onData)
      })
    })
  }

  attach(sock, initial) {
    this.buffer = initial ?? ''
    sock.on('data', (chunk) => {
      this.buffer += chunk.toString('utf8')
      let index
      while ((index = this.buffer.indexOf('\n')) >= 0) {
        const line = this.buffer.slice(0, index)
        this.buffer = this.buffer.slice(index + 1)
        this.onLine(line)
      }
    })
    sock.on('close', () => {
      this.sock = null
      this.failAll(Object.assign(new Error('helper 连接断开'), { code: 'helper-disconnected' }))
    })
    sock.on('error', () => { /* close 事件随后到达 */ })
  }

  readToken() {
    try {
      const existing = readFileSync(this.tokenFile, 'utf8').trim()
      if (existing.length >= 16) return existing
    } catch { /* 不存在则新建 */ }
    const token = randomBytes(16).toString('hex')
    try {
      mkdirSync(path.dirname(this.tokenFile), { recursive: true })
      writeFileSync(this.tokenFile, token + '\n', 'utf8')
    } catch { /* 写不了就让 helper 鉴权失败，调用方会报错 */ }
    return token
  }

  failAll(error) {
    for (const [, entry] of this.pending) {
      clearTimeout(entry.timer)
      entry.reject(error)
    }
    this.pending.clear()
  }

  onLine(line) {
    if (line.startsWith('!')) {
      this.lastEvent = line
      this.onEvent?.(line)
      return
    }
    const tokens = line.split(' ')
    const id = tokens[0]
    const entry = this.pending.get(id)
    if (entry === undefined) return
    this.pending.delete(id)
    clearTimeout(entry.timer)

    if (tokens[1] === 'ok') {
      entry.resolve(parsePairs(tokens.slice(2)))
    } else {
      const pairs = parsePairs(tokens.slice(2))
      entry.reject(Object.assign(new Error(pairs.msg ?? 'helper error'), {
        code: pairs.code ?? 'helper-error',
      }))
    }
  }

  async request(op, params = {}, timeoutMs = 8000) {
    await this.ensure()
    const id = String(++this.seq)
    const parts = [id, op]
    for (const [key, value] of Object.entries(params)) {
      if (value === undefined || value === null) continue
      parts.push(`${key}=${encodeURIComponent(String(value))}`)
    }
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => {
        this.pending.delete(id)
        reject(Object.assign(new Error(`helper 超时：${op}`), { code: 'helper-timeout' }))
      }, timeoutMs)
      this.pending.set(id, { resolve, reject, timer })
      try {
        this.sock.write(parts.join(' ') + '\n')
      } catch (error) {
        clearTimeout(timer)
        this.pending.delete(id)
        reject(error)
      }
    })
  }

  dispose() {
    this.failAll(new Error('helper-disposed'))
    const sock = this.sock
    this.sock = null
    if (sock === null) return
    try { sock.write('quit\n') } catch { /* ignore */ }
    setTimeout(() => { try { sock.destroy() } catch { /* ignore */ } }, 300).unref?.()
  }
}

function sleep(ms) {
  return new Promise((resolve) => setTimeout(resolve, ms))
}

function parsePairs(tokens) {
  const out = {}
  for (const token of tokens) {
    const eq = token.indexOf('=')
    if (eq <= 0) continue
    const key = token.slice(0, eq)
    const raw = token.slice(eq + 1)
    try { out[key] = decodeURIComponent(raw) } catch { out[key] = raw }
  }
  return out
}

// ---------------------------------------------------------------- plugin

export function apply(ctx, config = {}) {
  const cfg = {
    armMinutes: clamp(Number(config.armMinutes ?? ARM_MINUTES_DEFAULT), 1, ARM_MINUTES_MAX),
    requireApproval: config.requireApproval !== false,
    audit: config.audit !== false,
    helperPath: typeof config.helperPath === 'string' && config.helperPath.trim() !== ''
      ? config.helperPath.trim()
      : HELPER,
    port: Number(config.port ?? 47832),
    tokenFile: typeof config.tokenFile === 'string' && config.tokenFile.trim() !== ''
      ? config.tokenFile.trim()
      : path.join(HERE, '.runtime', 'token.txt'),
    autoElevate: config.autoElevate !== false,
  }

  const helper = new MouseCore({
    exePath: cfg.helperPath,
    port: cfg.port,
    tokenFile: cfg.tokenFile,
    autoElevate: cfg.autoElevate,
  })
  let armedUntil = 0
  let lastArmedReason = ''
  let userControlUntil = 0

  helper.onEvent = (line) => {
    // panic 是 helper 端的急停：立刻下膛，任何后续调用都得重新 arm。
    if (line.startsWith('!panic')) {
      armedUntil = 0
      lastArmedReason = 'panic'
      userControlUntil = 0
      cancelArmExpiry()
    }
    // 用户连续操控超过 3 秒：助手已把控制权整体交还，插件同步下膛。
    if (line.startsWith('!handover')) {
      armedUntil = 0
      lastArmedReason = 'handover'
      userControlUntil = 0
      cancelArmExpiry()
    }
    // 用户暂时接管：暂停所有写操作，等助手发 !resume 再恢复。
    if (line.startsWith('!human')) {
      userControlUntil = Date.now() + 1600
    }
    if (line.startsWith('!resume')) {
      userControlUntil = 0
    }
  }

  const isArmed = () => Date.now() < armedUntil
  const armedSecondsLeft = () => (isArmed() ? Math.ceil((armedUntil - Date.now()) / 1000) : 0)

  let armTimer = null

  /** 上膛到期后自动下膛：否则提示条和光环会一直挂在屏幕上。 */
  function scheduleArmExpiry(at) {
    if (armTimer !== null) clearTimeout(armTimer)
    armTimer = setTimeout(async () => {
      armTimer = null
      if (Date.now() < armedUntil) return
      armedUntil = 0
      lastArmedReason = 'expired'
      userControlUntil = 0
      try { await helper.request('disarm', {}, 3000) } catch { /* helper 可能已经断开 */ }
      audit({ action: 'arm-expired' })
    }, Math.max(0, at - Date.now()))
    armTimer.unref?.()
  }

  function cancelArmExpiry() {
    if (armTimer !== null) {
      clearTimeout(armTimer)
      armTimer = null
    }
  }

  function notArmed() {
    return {
      ok: false,
      code: 'not-armed',
      message: lastArmedReason === 'handover'
        ? '控制权已交还给你（你连续操控鼠标超过 3 秒）。要我继续，请再说一次「继续 / 开始用」。'
        : '鼠标未上膛：只有在用户明确说「开始用」之后才能调用 mouse_arm；平时不要调用任何会移动鼠标的工具。',
    }
  }

  function userInControl() {
    return {
      ok: false,
      code: 'user-in-control',
      message: '检测到你正在用鼠标：我暂停了。等你停手 1.5 秒我再继续；连续操控超过 3 秒则整体交还控制权。',
    }
  }

  function audit(entry) {
    if (!cfg.audit) return
    try {
      const dir = path.join(os.homedir(), '.dsh', 'mouse')
      mkdirSync(dir, { recursive: true })
      const stamp = new Date().toISOString().slice(0, 10)
      appendFileSync(
        path.join(dir, `audit-${stamp}.jsonl`),
        JSON.stringify({ time: new Date().toISOString(), ...entry }) + '\n',
      )
    } catch { /* 审计写失败不许阻断动作 */ }
  }

  function failure(error, fallbackCode) {
    return {
      ok: false,
      code: error?.code ?? fallbackCode ?? 'failed',
      message: error instanceof Error ? error.message : String(error),
    }
  }

  async function guarded(action, run) {
    if (!isArmed()) return notArmed()
    if (Date.now() < userControlUntil) return userInControl()
    try {
      const value = await run()
      audit({ action, ok: true, value })
      return { ok: true, ...value }
    } catch (error) {
      const failed = failure(error)
      audit({ action, ok: false, code: failed.code, message: failed.message })
      return failed
    }
  }

  const textOutput = {
    schema: { type: 'object', additionalProperties: true },
    render: (_args, value) => [{ type: 'text', text: JSON.stringify(value, null, 2) }],
  }

  const register = (definition) => ctx.tools.register({
    output: textOutput,
    ...definition,
  })

  // ------------------------------------------------------------ status

  register({
    name: 'mouse_status',
    description: '只读：鼠标是否上膛、剩余时间、当前光标坐标、显示器与 DPI、光标下的窗口。不会移动鼠标。',
    parameters: { type: 'object', additionalProperties: false, properties: {} },
    async execute() {
      const status = {
        ok: true,
        armed: isArmed(),
        armedSecondsLeft: armedSecondsLeft(),
        armedReason: lastArmedReason,
        userInControl: Date.now() < userControlUntil,
      }
      try {
        const [ping, pos, metrics, win] = await Promise.all([
          helper.request('ping', {}, 3000),
          helper.request('pos', {}, 3000),
          helper.request('metrics', {}, 3000),
          helper.request('win', {}, 3000),
        ])
        status.helper = { pid: Number(ping.pid), version: ping.ver, hotkey: ping.hotkey }
        status.cursor = { x: Number(pos.x), y: Number(pos.y) }
        status.screen = {
          virtual: {
            x: Number(metrics.vx), y: Number(metrics.vy),
            width: Number(metrics.vw), height: Number(metrics.vh),
          },
          monitors: Object.keys(metrics)
            .filter(key => /^m\d+$/.test(key))
            .map(key => metrics[key]),
        }
        status.window = { underCursor: win.under, foreground: win.fg }
      } catch (error) {
        status.helper = { error: error instanceof Error ? error.message : String(error) }
      }
      return status
    },
  })

  // --------------------------------------------------------------- arm

  register({
    name: 'mouse_arm',
    description: '解锁鼠标控制（上膛）。只有用户明确要求「开始用 / 帮我点 / 操作一下」时才调用；每次调用通常需要用户本人批准。解锁后到时自动失效。',
    parameters: {
      type: 'object',
      additionalProperties: false,
      properties: {
        minutes: { type: 'integer', minimum: 1, maximum: 60, description: '解锁时长（分钟），默认 5。' },
        reason: { type: 'string', description: '一句话说明接下来要做什么，会显示在审批请求里。' },
      },
    },
    async execute(args, exec) {
      const minutes = clamp(Number(args.minutes ?? cfg.armMinutes), 1, ARM_MINUTES_MAX)
      const reason = typeof args.reason === 'string' && args.reason.trim() !== ''
        ? args.reason.trim()
        : '允许 agent 临时操控桌面鼠标'

      if (cfg.requireApproval) {
        const approval = ctx.get?.('approval')
        if (approval?.request === undefined) {
          return { ok: false, code: 'approval-unavailable', message: '当前环境没有审批服务，拒绝上膛（把 requireApproval 设为 false 才能跳过）。' }
        }
        if (exec?.agent === undefined) {
          return { ok: false, code: 'approval-unavailable', message: '没有 agent 上下文，无法发起审批。' }
        }
        let outcome
        try {
          outcome = await approval.request({
            agent: exec.agent,
            toolName: 'mouse_arm',
            reason,
            displayReason: { en: reason, zh: reason },
          })
        } catch (error) {
          return failure(error, 'approval-failed')
        }
        if (outcome !== 'allowed-once') {
          return { ok: false, code: 'arm-denied', message: `用户未批准（${outcome}），鼠标保持锁定。` }
        }
      }

      try {
        await helper.request('arm', {}, 3000)
      } catch (error) {
        return failure(error, 'helper-unavailable')
      }

      armedUntil = Date.now() + minutes * 60_000
      lastArmedReason = reason
      userControlUntil = 0
      scheduleArmExpiry(armedUntil)
      audit({ action: 'arm', minutes, reason })
      return {
        ok: true,
        armed: true,
        minutes,
        expiresAt: new Date(armedUntil).toISOString(),
        note: '现在可以调用 mouse_move / mouse_click / mouse_drag / mouse_scroll。结束后请主动 mouse_disarm。',
      }
    },
  })

  register({
    name: 'mouse_disarm',
    description: '立即锁定鼠标（下膛），并释放所有按住的鼠标键。随时可用。',
    parameters: { type: 'object', additionalProperties: false, properties: {} },
    async execute() {
      armedUntil = 0
      lastArmedReason = 'manual'
      userControlUntil = 0
      cancelArmExpiry()
      try { await helper.request('disarm', {}, 3000) } catch { /* ignore */ }
      audit({ action: 'disarm' })
      return { ok: true, armed: false }
    },
  })

  // ------------------------------------------------------------- move

  register({
    name: 'mouse_move',
    description: '把鼠标移到屏幕坐标 (x, y)。坐标是物理像素（mouse_status 里 screen.virtual 的坐标系）。需要先 mouse_arm。',
    parameters: {
      type: 'object',
      additionalProperties: false,
      properties: {
        x: { type: 'integer', description: '目标 x（物理像素）' },
        y: { type: 'integer', description: '目标 y（物理像素）' },
        durationMs: { type: 'integer', minimum: 0, maximum: 3000, description: '移动耗时，默认 260ms；0 = 瞬移。' },
      },
      required: ['x', 'y'],
    },
    async execute(args) {
      return guarded('move', async () => {
        const value = await helper.request('move', {
          x: Math.round(Number(args.x)),
          y: Math.round(Number(args.y)),
          ms: clamp(Number(args.durationMs ?? 260), 0, 3000),
        }, 10_000)
        return { cursor: { x: Number(value.x), y: Number(value.y) } }
      })
    },
  })

  // ------------------------------------------------------------- click

  register({
    name: 'mouse_click',
    description: '在屏幕坐标点击（左/右/中键，可双击）。省略 x,y 则在当前光标处点击。需要先 mouse_arm。',
    parameters: {
      type: 'object',
      additionalProperties: false,
      properties: {
        x: { type: 'integer', description: '可选；省略=当前位置' },
        y: { type: 'integer', description: '可选；省略=当前位置' },
        button: { type: 'string', enum: ['left', 'right', 'middle'], description: '默认 left' },
        count: { type: 'integer', minimum: 1, maximum: 3, description: '点击次数，默认 1（2=双击）' },
        holdMs: { type: 'integer', minimum: 10, maximum: 2000, description: '按下保持时长，默认 45ms' },
        settleMs: { type: 'integer', minimum: 0, maximum: 1000, description: '移动后到按下的停顿，默认 60ms' },
      },
    },
    async execute(args) {
      return guarded('click', async () => {
        const params = {
          button: args.button ?? 'left',
          count: clamp(Number(args.count ?? 1), 1, 3),
          hold: clamp(Number(args.holdMs ?? 45), 10, 2000),
          settle: clamp(Number(args.settleMs ?? 60), 0, 1000),
        }
        if (Number.isFinite(Number(args.x)) && Number.isFinite(Number(args.y))) {
          params.x = Math.round(Number(args.x))
          params.y = Math.round(Number(args.y))
        }
        const value = await helper.request('click', params, 12_000)
        return { clicked: params.button, count: params.count, cursor: { x: Number(value.x), y: Number(value.y) } }
      })
    },
  })

  // -------------------------------------------------------------- drag

  register({
    name: 'mouse_drag',
    description: '按住鼠标从一个点拖到另一个点（如拖窗口、拖文件）。需要先 mouse_arm；拖动途中一旦检测到人手接管会立刻松手并报错。',
    parameters: {
      type: 'object',
      additionalProperties: false,
      properties: {
        fromX: { type: 'integer' }, fromY: { type: 'integer' },
        toX: { type: 'integer' }, toY: { type: 'integer' },
        button: { type: 'string', enum: ['left', 'right', 'middle'], description: '默认 left' },
        durationMs: { type: 'integer', minimum: 100, maximum: 5000, description: '拖动耗时，默认按距离估算' },
      },
      required: ['fromX', 'fromY', 'toX', 'toY'],
    },
    async execute(args) {
      return guarded('drag', async () => {
        const points = `${Math.round(Number(args.fromX))},${Math.round(Number(args.fromY))};${Math.round(Number(args.toX))},${Math.round(Number(args.toY))}`
        const value = await helper.request('drag', {
          pts: points,
          button: args.button ?? 'left',
          ms: Number.isFinite(Number(args.durationMs)) ? clamp(Number(args.durationMs), 100, 5000) : 0,
        }, 20_000)
        return { dragged: points, cursor: { x: Number(value.x), y: Number(value.y) } }
      })
    },
  })

  // ------------------------------------------------------------ scroll

  register({
    name: 'mouse_scroll',
    description: '滚轮。notches 正数=向下、负数=向上（一格=120 单位）。可选把光标先移到 (x, y)。需要先 mouse_arm。',
    parameters: {
      type: 'object',
      additionalProperties: false,
      properties: {
        notches: { type: 'integer', minimum: -20, maximum: 20, description: '滚动格数，正=下' },
        x: { type: 'integer', description: '可选：先移到这里再滚' },
        y: { type: 'integer', description: '可选：先移到这里再滚' },
      },
      required: ['notches'],
    },
    async execute(args) {
      return guarded('scroll', async () => {
        const notches = clamp(Number(args.notches), -20, 20)
        if (Number.isFinite(Number(args.x)) && Number.isFinite(Number(args.y))) {
          await helper.request('move', {
            x: Math.round(Number(args.x)),
            y: Math.round(Number(args.y)),
            ms: 120,
          }, 5000)
        }
        const value = await helper.request('wheel', { dx: 0, dy: -120 * notches }, 5000)
        return { notches, cursor: { x: Number(value.x), y: Number(value.y) } }
      })
    },
  })

  // -------------------------------------------------------- hold / up

  register({
    name: 'mouse_hold',
    description: '按住某个鼠标键不放（游戏/连续操作）。必须用 mouse_release 松开；插件下膛或 panic 会强制松开。需要先 mouse_arm。',
    parameters: {
      type: 'object',
      additionalProperties: false,
      properties: {
        button: { type: 'string', enum: ['left', 'right', 'middle'], description: '默认 left' },
      },
    },
    async execute(args) {
      return guarded('hold', async () => {
        await helper.request('down', { button: args.button ?? 'left' }, 5000)
        return { holding: args.button ?? 'left' }
      })
    },
  })

  register({
    name: 'mouse_release',
    description: '松开鼠标键（与 mouse_hold 配对）。随时可用，即使已下膛也会执行。',
    parameters: {
      type: 'object',
      additionalProperties: false,
      properties: {
        button: { type: 'string', enum: ['left', 'right', 'middle'], description: '默认 left' },
      },
    },
    async execute(args) {
      try {
        await helper.request('up', { button: args.button ?? 'left' }, 5000)
        return { released: args.button ?? 'left' }
      } catch (error) {
        return failure(error)
      }
    },
  })

  // ------------------------------------------------------------- abort

  register({
    name: 'mouse_abort',
    description: '急停：释放所有鼠标键并立即下膛。任何时候都可以调用，不需要上膛。',
    parameters: { type: 'object', additionalProperties: false, properties: {} },
    async execute() {
      armedUntil = 0
      lastArmedReason = 'abort'
      cancelArmExpiry()
      try { await helper.request('abort', {}, 3000) } catch { /* ignore */ }
      audit({ action: 'abort' })
      return { ok: true, armed: false, aborted: true }
    },
  })

  // ----------------------------------------------------------- windows

  register({
    name: 'mouse_windows',
    description: '只读：光标下窗口和前台窗口的标题 / pid。用来确认“我要点的到底是什么”。不会移动鼠标。',
    parameters: { type: 'object', additionalProperties: false, properties: {} },
    async execute() {
      try {
        const win = await helper.request('win', {}, 3000)
        return { ok: true, underCursor: win.under, foreground: win.fg }
      } catch (error) {
        return failure(error)
      }
    },
  })

  // --------------------------------------------------------------- window

  register({
    name: 'win_list',
    description: '只读：列出可见的顶层窗口（标题 / 进程 / 位置）。用来挑「要关哪个」。不会移动鼠标。',
    parameters: {
      type: 'object',
      additionalProperties: false,
      properties: {
        limit: { type: 'integer', minimum: 1, maximum: 100, description: '最多列几个，默认 30' },
      },
    },
    async execute(args) {
      try {
        const value = await helper.request('wins', {
          limit: clamp(Number(args.limit ?? 30), 1, 100),
        }, 10_000)
        const windows = Object.keys(value)
          .filter(key => /^w\d+$/.test(key))
          .map((key) => {
            const [title, pid, process, rect, hwnd] = String(value[key]).split('|')
            const [x, y, w, h] = String(rect).split(',').map(Number)
            return {
              hwnd: Number(hwnd),
              title,
              pid: Number(pid),
              process,
              rect: { x, y, width: w, height: h },
            }
          })
        return { ok: true, count: windows.length, windows }
      } catch (error) {
        return failure(error)
      }
    },
  })

  register({
    name: 'win_close',
    description: '关闭一个窗口：优先发 WM_CLOSE（等同点 ✕，程序可以弹保存确认），被拒绝时不会强杀。需要先 mouse_arm。',
    parameters: {
      type: 'object',
      additionalProperties: false,
      properties: {
        target: { type: 'string', description: 'under=光标下 / foreground=前台 / hwnd:12345 / title:记事本' },
        clickX: { type: 'boolean', description: 'WM_CLOSE 无效时，若该窗口在前台，点一下右上角 ✕（默认 false）' },
      },
      required: ['target'],
    },
    async execute(args) {
      return guarded('win_close', async () => {
        const value = await helper.request('winclose', {
          target: args.target,
          clickx: args.clickX === true ? 1 : 0,
        }, 15_000)
        return {
          closed: true,
          method: String(value.method ?? '').trim(),
          pid: Number(value.pid ?? 0),
          process: String(value.process ?? '').trim(),
        }
      })
    },
  })

  register({
    name: 'win_move',
    description: '移动/调整窗口的位置和大小（例如把挡住副屏的窗口挪开、或挪到主屏）。需要先 mouse_arm。',
    parameters: {
      type: 'object',
      additionalProperties: false,
      properties: {
        target: { type: 'string', description: 'under / foreground / hwnd:N / title:文本' },
        x: { type: 'integer', description: '新的左上角 x（物理像素）' },
        y: { type: 'integer', description: '新的左上角 y（物理像素）' },
        width: { type: 'integer', description: '可选：新宽度；省略保持原宽' },
        height: { type: 'integer', description: '可选：新高度；省略保持原高' },
      },
      required: ['target', 'x', 'y'],
    },
    async execute(args) {
      return guarded('win_move', async () => {
        const value = await helper.request('winmove', {
          target: args.target,
          x: Math.round(Number(args.x)),
          y: Math.round(Number(args.y)),
          w: args.width,
          h: args.height,
        }, 10_000)
        return {
          moved: true,
          rect: {
            x: Number(value.x),
            y: Number(value.y),
            width: Number(value.w),
            height: Number(value.h),
          },
        }
      })
    },
  })

  // ------------------------------------------------------- ui automation

  register({
    name: 'ui_inspect',
    description: '只读：用 UI Automation 列出前台窗口里的控件（按钮/单选/复选/下拉/输入框），带名称、类型、位置、可用性。用来读懂「请选择 32 位 / 64 位」这类弹窗。不会移动鼠标。',
    parameters: {
      type: 'object',
      additionalProperties: false,
      properties: {
        depth: { type: 'integer', minimum: 1, maximum: 6, description: '遍历深度，默认 3' },
        max: { type: 'integer', minimum: 5, maximum: 200, description: '最多返回几个控件，默认 60' },
        hwnd: { type: 'integer', description: '可选：窗口句柄（CEF 弹窗不抢前台时用），省略则读前台窗口' },
      },
    },
    async execute(args) {
      try {
        const value = await helper.request('uiinspect', {
          depth: clamp(Number(args.depth ?? 3), 1, 6),
          max: clamp(Number(args.max ?? 60), 5, 200),
          hwnd: args.hwnd,
        }, 15_000)
        const elements = Object.keys(value)
          .filter(key => /^e\d+$/.test(key))
          .map((key) => {
            const [name, type, automationId, rect, enabled, offscreen, flags] = String(value[key]).split('|')
            const [x, y, w, h] = String(rect).split(',').map(Number)
            return {
              index: Number(key.slice(1)),
              name,
              type: String(type).replace('ControlType.', ''),
              automationId,
              rect: { x, y, width: w, height: h },
              enabled: enabled === '1',
              offscreen: offscreen === '1',
              patterns: flags,
            }
          })
        return { ok: true, window: value.window, count: elements.length, elements }
      } catch (error) {
        return failure(error)
      }
    },
  })

  register({
    name: 'ui_invoke',
    description: '触发前台窗口里的一个控件：按序号（来自 ui_inspect）或名称片段匹配，优先 UIA 的 Invoke/Select/Toggle，失败则点它的中心。需要先 mouse_arm。',
    parameters: {
      type: 'object',
      additionalProperties: false,
      properties: {
        target: { type: 'string', description: '控件序号，或名称片段，例如 "64 位"' },
        hwnd: { type: 'integer', description: '可选：窗口句柄；省略则用前台窗口' },
      },
      required: ['target'],
    },
    async execute(args) {
      return guarded('ui_invoke', async () => {
        const value = await helper.request('uiinvoke', { target: String(args.target), hwnd: args.hwnd }, 15_000)
        return {
          invoked: true,
          method: String(value.method ?? '').trim(),
          name: String(value.name ?? '').trim(),
          x: value.x === undefined ? undefined : Number(value.x),
          y: value.y === undefined ? undefined : Number(value.y),
        }
      })
    },
  })

  // ------------------------------------------------------------- keyboard

  register({
    name: 'keys',
    description: '发送键盘输入：组合键（ctrl+c / ctrl+v / ctrl+shift+s / alt+f4 / enter）、直接输入一段文字（Unicode，中文也行）、或按住/松开单个键。需要先 mouse_arm。',
    parameters: {
      type: 'object',
      additionalProperties: false,
      properties: {
        chord: { type: 'string', description: '组合键，例如 "ctrl+c"、"ctrl+shift+s"、"alt+f4"、"enter"' },
        text: { type: 'string', description: '要输入的文字（逐字符 Unicode 注入，不受输入法影响）' },
        down: { type: 'string', description: '按住某个键，例如 "shift"' },
        up: { type: 'string', description: '松开某个键' },
      },
    },
    async execute(args) {
      return guarded('keys', async () => {
        const value = await helper.request('keys', {
          chord: args.chord,
          text: args.text,
          down: args.down,
          up: args.up,
        }, 20_000)
        return { ok: true, ...value }
      })
    },
  })

  register({
    name: 'mouse_wake',
    description: '把光标移到目标点并画几圈抖动，让人一眼看到「要在这里输入」。打字前用它指位置。需要先 mouse_arm。',
    parameters: {
      type: 'object',
      additionalProperties: false,
      properties: {
        x: { type: 'integer', description: '可选：先移到这里（物理像素）' },
        y: { type: 'integer', description: '可选：先移到这里（物理像素）' },
        shake: { type: 'integer', minimum: 1, maximum: 6, description: '抖动圈数，默认 3' },
      },
    },
    async execute(args) {
      return guarded('mouse_wake', async () => {
        const value = await helper.request('wake', {
          x: args.x,
          y: args.y,
          shake: clamp(Number(args.shake ?? 3), 1, 6),
        }, 10_000)
        return { woken: true, cursor: { x: Number(value.x), y: Number(value.y) } }
      })
    },
  })

  // ----------------------------------------------------------- screenshot

  register({
    name: 'mouse_screenshot',
    description: '只读：截屏存成 PNG 并返回文件路径（随后用 read_image 看图）。可截整块虚拟桌面、单个显示器或指定区域。不会移动鼠标。',
    parameters: {
      type: 'object',
      additionalProperties: false,
      properties: {
        monitor: { type: 'integer', minimum: 0, maximum: 8, description: '0=整块虚拟桌面（默认）；1..N=第 N 个显示器（顺序同 mouse_status.screen.monitors）' },
        x: { type: 'integer', description: '可选：区域左上角 x（物理像素）' },
        y: { type: 'integer', description: '可选：区域左上角 y（物理像素）' },
        width: { type: 'integer', minimum: 0, maximum: 8000, description: '可选：区域宽度' },
        height: { type: 'integer', minimum: 0, maximum: 8000, description: '可选：区域高度' },
        hideOverlay: { type: 'boolean', description: '可选：截图时临时隐藏提示条与光环（默认 false）' },
        path: { type: 'string', description: '可选：保存到的绝对路径；默认写临时目录' },
      },
    },
    async execute(args) {
      try {
        const file = typeof args.path === 'string' && args.path.trim() !== ''
          ? args.path.trim()
          : path.join(os.tmpdir(), 'dsh-mouse', `shot-${Date.now()}.png`)
        const value = await helper.request('shot', {
          path: file,
          x: args.x,
          y: args.y,
          w: args.width,
          h: args.height,
          monitor: args.monitor,
          hideoverlay: args.hideOverlay === true ? 1 : 0,
        }, 20_000)
        return {
          ok: true,
          file: value.path,
          width: Number(value.w),
          height: Number(value.h),
          origin: { x: Number(value.x), y: Number(value.y) },
        }
      } catch (error) {
        return failure(error)
      }
    },
  })

  // ---------------------------------------------------------- lifecycle

  if (typeof ctx.effect === 'function') {
    ctx.effect(() => () => {
      armedUntil = 0
      helper.dispose()
    }, 'dsh-mouse: helper 与上膛状态')
  }
}

function clamp(value, min, max) {
  if (!Number.isFinite(value)) return min
  return Math.min(max, Math.max(min, Math.trunc(value)))
}
