import { spawn } from 'node:child_process'
import fs from 'node:fs'
import http from 'node:http'
import os from 'node:os'
import path from 'node:path'
import { fileURLToPath } from 'node:url'

const __dirname = path.dirname(fileURLToPath(import.meta.url))
const repoRoot = path.resolve(__dirname, '..')

const args = process.argv.slice(2)
const jsonOnly = args.includes('--json')
const getFlag = (flag, def) => {
  const i = args.indexOf(flag)
  return i >= 0 && i + 1 < args.length ? args[i + 1] : def
}
const wwwroot = path.resolve(getFlag('--wwwroot', path.join(repoRoot, 'src/ClickToHandler.Collector/wwwroot')))
const samples = Number(getFlag('--samples', '5'))

function findHeadlessShell() {
  if (process.env.CHROME_HEADLESS_SHELL) {
    if (fs.existsSync(process.env.CHROME_HEADLESS_SHELL)) return process.env.CHROME_HEADLESS_SHELL
    throw new Error(`CHROME_HEADLESS_SHELL does not exist: ${process.env.CHROME_HEADLESS_SHELL}`)
  }
  for (const dir of (process.env.PATH || '').split(path.delimiter)) {
    if (!dir) continue
    const candidate = path.join(dir, 'chrome-headless-shell')
    if (fs.existsSync(candidate)) return candidate
  }
  const searchRoots = [
    path.join(os.homedir(), '.cache', 'puppeteer', 'chrome-headless-shell'),
    path.join(os.homedir(), '.cache', 'ms-playwright'),
  ]
  for (const base of searchRoots) {
    if (!fs.existsSync(base)) continue
    const stack = [base]
    while (stack.length > 0) {
      const dir = stack.pop()
      for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
        const full = path.join(dir, entry.name)
        if (entry.isDirectory()) stack.push(full)
        else if (entry.name === 'chrome-headless-shell') return full
      }
    }
  }
  throw new Error('chrome-headless-shell not found. Set CHROME_HEADLESS_SHELL to the headless browser binary.')
}

const EPOCH = 1735689600000000000n
function makeSpan(traceId, spanId, parentSpanId, name, kind, startMs, endMs, attrs = {}) {
  return {
    traceId, spanId, parentSpanId, name, kind, service: 'bench-api', scope: 'ClickToHandler.Components',
    startUnixNano: String(EPOCH + BigInt(startMs) * 1_000_000n),
    endUnixNano: String(EPOCH + BigInt(endMs) * 1_000_000n),
    durationMs: endMs - startMs, status: 'ok', statusMessage: null, attributes: attrs, events: [],
    resource: { 'service.name': 'bench-api', 'click_to_handler.sampling': 'click-to-handler' },
  }
}
function makeNode(span, kind, children = []) {
  return { span, kind, evidence: 'executed', correlation: null, code: null, gaps: [], children }
}

function makeWideTrace(traceId, label, count, startOffsetMs) {
  const kids = []
  for (let i = 4; i <= count; i++) {
    const id = i.toString(16).padStart(16, '0')
    const name = i === count ? `tail-wide-${count}` : i % 5 === 0 ? 'SELECT orders' : `work-${i}`
    kids.push(makeNode(makeSpan(traceId, id, '0000000000000003', name, i % 5 === 0 ? 'client' : 'internal', (i - 4) * 2 + 3, (i - 4) * 2 + 4), i % 5 === 0 ? 'database' : 'internal'))
  }
  const handler = makeNode(makeSpan(traceId, '0000000000000003', '0000000000000002', 'handler Batch.Run', 'internal', 2, count * 2 + 98), 'handler', kids)
  const endpoint = makeNode(makeSpan(traceId, '0000000000000002', '0000000000000001', `endpoint POST /api/wide-${count}`, 'internal', 1, count * 2 + 99), 'endpoint', [handler])
  const root = makeNode(makeSpan(traceId, '0000000000000001', null, `POST /api/wide-${count}`, 'server', 0, count * 2 + 100, { 'http.request.method': 'POST', 'http.route': `/api/wide-${count}`, 'http.response.status_code': 200 }), 'server', [endpoint])
  const summary = {
    traceId, startUnixNano: String(EPOCH + BigInt(startOffsetMs) * 1_000_000n), durationMs: count * 2 + 100,
    interaction: label, correlation: 'explicit', method: 'POST', route: `/api/wide-${count}`, statusCode: 200,
    hasError: false, spanCount: count, sampling: 'click-to-handler',
  }
  return { summary, roots: [root], truncated: false, explanation: [{ kind: 'request', text: `POST /api/wide-${count} returned 200.`, spanIds: ['0000000000000001'] }] }
}

function makeDeepTrace(traceId, label, count, startOffsetMs) {
  let child = null
  for (let i = count; i >= 1; i--) {
    const id = i.toString(16).padStart(16, '0')
    const pid = i > 1 ? (i - 1).toString(16).padStart(16, '0') : null
    const name = i === 1 ? `POST /api/deep-${count}` : i === count ? `tail-deep-${count}` : `step-${i}`
    child = makeNode(makeSpan(traceId, id, pid, name, i === 1 ? 'server' : 'internal', i, count * 2 - i + 10), i === 1 ? 'server' : 'internal', child ? [child] : [])
  }
  const summary = {
    traceId, startUnixNano: String(EPOCH + BigInt(startOffsetMs) * 1_000_000n), durationMs: count * 2 + 10,
    interaction: label, correlation: 'explicit', method: 'POST', route: `/api/deep-${count}`, statusCode: 200,
    hasError: false, spanCount: count, sampling: 'click-to-handler',
  }
  return { summary, roots: [child], truncated: false, explanation: [{ kind: 'request', text: `POST /api/deep-${count} returned 200.`, spanIds: ['0000000000000001'] }] }
}

const wide2kId = '00000000000000000000000000000001'
const deep2kId = '00000000000000000000000000000002'
const wide5kId = '00000000000000000000000000000003'
const wide2kView = makeWideTrace(wide2kId, 'Wide 2000', 2000, 30)
const deep2kView = makeDeepTrace(deep2kId, 'Deep 2000', 2000, 20)
const wide5kView = makeWideTrace(wide5kId, 'Wide 5000', 5000, 10)
const tracesJson = JSON.stringify([wide2kView.summary, deep2kView.summary, wide5kView.summary])
const byIdJson = new Map([
  [wide2kId, JSON.stringify(wide2kView)],
  [deep2kId, JSON.stringify(deep2kView)],
  [wide5kId, JSON.stringify(wide5kView)],
])
const infoJson = JSON.stringify({ version: '0.2.0', sourceRoots: [], editor: { kind: 'none', available: false } })

const mimeTypes = { '.html': 'text/html; charset=utf-8', '.js': 'application/javascript; charset=utf-8', '.css': 'text/css; charset=utf-8', '.woff2': 'font/woff2', '.svg': 'image/svg+xml' }

const server = http.createServer((req, res) => {
  const urlPath = (req.url || '/').split('?')[0]
  if (urlPath === '/api/info') { res.writeHead(200, { 'content-type': 'application/json' }); res.end(infoJson); return }
  if (urlPath === '/api/traces') { res.writeHead(200, { 'content-type': 'application/json' }); res.end(tracesJson); return }
  if (urlPath.startsWith('/api/traces/')) {
    const body = byIdJson.get(urlPath.slice('/api/traces/'.length))
    if (body) { res.writeHead(200, { 'content-type': 'application/json' }); res.end(body); return }
  }
  if (urlPath.startsWith('/live')) { res.writeHead(404); res.end(); return }
  const rel = urlPath === '/' ? 'index.html' : urlPath.replace(/^\/+/, '')
  const filePath = path.join(wwwroot, rel)
  if (!filePath.startsWith(wwwroot) || !fs.existsSync(filePath)) { res.writeHead(404); res.end(); return }
  const ext = path.extname(filePath)
  res.writeHead(200, { 'content-type': mimeTypes[ext] || 'application/octet-stream' })
  fs.createReadStream(filePath).pipe(res)
})

await new Promise(resolve => server.listen(0, '127.0.0.1', resolve))
const { port } = server.address()
const baseUrl = `http://127.0.0.1:${port}/`

const chromePath = findHeadlessShell()
const userDataDir = fs.mkdtempSync(path.join(os.tmpdir(), 'click-to-handler-chs-'))
const chrome = spawn(chromePath, [
  '--headless', '--disable-gpu', '--no-sandbox', '--disable-dev-shm-usage',
  '--remote-debugging-port=0', '--window-size=1440,900', `--user-data-dir=${userDataDir}`, 'about:blank',
], { stdio: ['ignore', 'ignore', 'pipe'] })

let wsUrl
try {
  wsUrl = await new Promise((resolve, reject) => {
    let errBuf = ''
    const timer = setTimeout(() => reject(new Error(`chrome-headless-shell start timeout:\n${errBuf}`)), 15_000)
    chrome.stderr.on('data', chunk => {
      errBuf += chunk.toString()
      const m = errBuf.match(/DevTools listening on (ws:\/\/[^\s]+)/)
      if (m) { clearTimeout(timer); resolve(m[1]) }
    })
    chrome.once('exit', code => { clearTimeout(timer); reject(new Error(`chrome exited ${code}: ${errBuf}`)) })
  })

  const browserWs = new WebSocket(wsUrl)
  await new Promise((resolve, reject) => { browserWs.onopen = resolve; browserWs.onerror = reject })
  let msgId = 0
  const pending = new Map()
  browserWs.onmessage = ev => {
    const msg = JSON.parse(ev.data.toString())
    if (msg.id && pending.has(msg.id)) {
      const { resolve, reject } = pending.get(msg.id)
      pending.delete(msg.id)
      if (msg.error) reject(new Error(msg.error.message))
      else resolve(msg.result)
    }
  }
  const send = (method, params = {}, sessionId = undefined) => new Promise((resolve, reject) => {
    const id = ++msgId
    pending.set(id, { resolve, reject })
    browserWs.send(JSON.stringify(sessionId ? { id, method, params, sessionId } : { id, method, params }))
  })

  const { targetId } = await send('Target.createTarget', { url: 'about:blank' })
  const { sessionId } = await send('Target.attachToTarget', { targetId, flatten: true })
  await send('Page.enable', {}, sessionId)
  await send('Runtime.enable', {}, sessionId)

  const evalJs = async expr => {
    const res = await send('Runtime.evaluate', { expression: expr, awaitPromise: true, returnByValue: true }, sessionId)
    if (res.exceptionDetails) throw new Error(res.exceptionDetails.text || 'Runtime exception')
    return res.result.value
  }

  await send('Page.navigate', { url: baseUrl }, sessionId)
  await evalJs(`new Promise((resolve, reject) => {
    const deadline = Date.now() + 15000
    const check = () => {
      if (document.querySelector('[role="treeitem"]')) return requestAnimationFrame(() => requestAnimationFrame(() => resolve(true)))
      if (Date.now() > deadline) return reject(new Error('timeout waiting for initial tree'))
      setTimeout(check, 20)
    }
    check()
  })`)

  const switchTo = async (label, expectedText, tailName) => evalJs(`new Promise((resolve, reject) => {
    const btn = Array.from(document.querySelectorAll('aside[aria-label="Recent activity"] button')).find(b => b.textContent.includes(${JSON.stringify(label)}))
    if (!btn) return reject(new Error('button not found: ' + ${JSON.stringify(label)}))
    const t0 = performance.now()
    btn.click()
    const deadline = Date.now() + 15000
    const poll = () => {
      const items = document.querySelectorAll('[role="treeitem"]')
      if (items.length > 0 && items[0].textContent.includes(${JSON.stringify(expectedText)})) {
        return requestAnimationFrame(() => requestAnimationFrame(() => {
          const elapsed = performance.now() - t0
          window.getSelection()?.removeAllRanges()
          const foundTail = window.find(${JSON.stringify(tailName)})
          resolve({ ms: elapsed, domNodes: document.querySelectorAll('[role="treeitem"]').length, foundTail })
        }))
      }
      if (Date.now() > deadline) return reject(new Error('timeout switching to ' + ${JSON.stringify(label)}))
      requestAnimationFrame(poll)
    }
    requestAnimationFrame(poll)
  })`)

  // Warmup
  await switchTo('Deep 2000', 'POST /api/deep-2000', 'tail-deep-2000')
  await switchTo('Wide 5000', 'POST /api/wide-5000', 'tail-wide-5000')
  await switchTo('Wide 2000', 'POST /api/wide-2000', 'tail-wide-2000')

  const wide2kTimes = [], deep2kTimes = [], wide5kTimes = []
  let wide2kInfo, deep2kInfo, wide5kInfo
  for (let i = 0; i < samples; i++) {
    deep2kInfo = await switchTo('Deep 2000', 'POST /api/deep-2000', 'tail-deep-2000')
    deep2kTimes.push(deep2kInfo.ms * 1000)
    wide5kInfo = await switchTo('Wide 5000', 'POST /api/wide-5000', 'tail-wide-5000')
    wide5kTimes.push(wide5kInfo.ms * 1000)
    wide2kInfo = await switchTo('Wide 2000', 'POST /api/wide-2000', 'tail-wide-2000')
    wide2kTimes.push(wide2kInfo.ms * 1000)
  }

  const stat = (name, arr, info) => {
    const s = [...arr].sort((a, b) => a - b)
    const p = q => s[Math.floor(q * (s.length - 1))]
    return { Name: name, MedianUs: p(0.5), MinUs: s[0], MaxUs: s[s.length - 1], P25Us: p(0.25), P75Us: p(0.75), AllocBytes: info.domNodes, FoundTail: info.foundTail }
  }
  const rows = [
    stat('browser/paint-wide-2000spans', wide2kTimes, wide2kInfo),
    stat('browser/paint-deep-2000spans', deep2kTimes, deep2kInfo),
    stat('browser/paint-wide-5000spans', wide5kTimes, wide5kInfo),
  ]
  if (jsonOnly) {
    console.log(JSON.stringify(rows, null, 2))
  } else {
    for (const r of rows) {
      console.log(`${r.Name.padEnd(32)} median=${(r.MedianUs / 1000).toFixed(2)} ms  range=[${(r.MinUs / 1000).toFixed(2)}..${(r.MaxUs / 1000).toFixed(2)} ms]  domTreeItems=${r.AllocBytes}  window.find(tail)=${r.FoundTail}`)
    }
  }
  browserWs.close()
} finally {
  server.close()
  chrome.kill('SIGTERM')
  await new Promise(r => setTimeout(r, 200))
  if (chrome.exitCode === null) chrome.kill('SIGKILL')
  fs.rmSync(userDataDir, { recursive: true, force: true })
}
