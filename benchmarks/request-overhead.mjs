import { execFileSync, spawn } from 'node:child_process'
import http from 'node:http'
import net from 'node:net'
import path from 'node:path'
import { performance } from 'node:perf_hooks'
import { fileURLToPath } from 'node:url'

const __dirname = path.dirname(fileURLToPath(import.meta.url))
const repoRoot = path.resolve(__dirname, '..')

const args = process.argv.slice(2)
const getNum = (flag, def) => {
  const i = args.indexOf(flag)
  return i >= 0 && i + 1 < args.length ? Number(args[i + 1]) : def
}
const rounds = getNum('--rounds', 5)
const warmupCount = getNum('--warmup', 100)
const measureCount = getNum('--requests', 400)
const syncCommitOff = args.includes('--sync-commit-off')

const dotnetBin = process.env.DOTNET_BIN || (process.env.DOTNET_ROOT ? path.join(process.env.DOTNET_ROOT, 'dotnet') : 'dotnet')

function freePort() {
  return new Promise((resolve, reject) => {
    const s = net.createServer()
    s.listen(0, '127.0.0.1', () => {
      const { port } = s.address()
      s.close(err => (err ? reject(err) : resolve(port)))
    })
    s.on('error', reject)
  })
}

const sleep = ms => new Promise(r => setTimeout(r, ms))

function httpRequest(agent, port, method, reqPath, body) {
  return new Promise((resolve, reject) => {
    const payload = body ? Buffer.from(body) : null
    const headers = payload ? { 'content-type': 'application/json', 'content-length': payload.length } : {}
    const req = http.request({ host: '127.0.0.1', port, method, path: reqPath, headers, agent }, res => {
      res.resume()
      res.on('end', () => resolve(res.statusCode))
    })
    req.on('error', reject)
    if (payload) req.write(payload)
    req.end()
  })
}

async function waitForHttp(port, reqPath, proc = null, timeoutMs = 20_000) {
  const deadline = Date.now() + timeoutMs
  const agent = new http.Agent({ keepAlive: false })
  while (Date.now() < deadline) {
    if (proc && proc.exitCode !== null) throw new Error(`Process exited early with code ${proc.exitCode}`)
    try {
      const status = await httpRequest(agent, port, 'GET', reqPath)
      if (status && status < 500) return
    } catch {
      // retry
    }
    await sleep(100)
  }
  throw new Error(`Timed out waiting for http://127.0.0.1:${port}${reqPath}`)
}

async function measureEndpoint(agent, port, method, reqPath, body, warmup, count) {
  for (let i = 0; i < warmup; i++) {
    const code = await httpRequest(agent, port, method, reqPath, body)
    if (code >= 400) throw new Error(`${method} ${reqPath} returned ${code}`)
  }
  const latenciesUs = new Array(count)
  for (let i = 0; i < count; i++) {
    const t0 = performance.now()
    const code = await httpRequest(agent, port, method, reqPath, body)
    const t1 = performance.now()
    if (code >= 400) throw new Error(`${method} ${reqPath} returned ${code}`)
    latenciesUs[i] = (t1 - t0) * 1000
  }
  latenciesUs.sort((a, b) => a - b)
  const p = q => latenciesUs[Math.min(latenciesUs.length - 1, Math.floor(q * latenciesUs.length))]
  const mean = latenciesUs.reduce((a, b) => a + b, 0) / latenciesUs.length
  return { medianUs: p(0.5), p95Us: p(0.95), meanUs: mean }
}

function stopChild(child) {
  return new Promise(resolve => {
    if (!child || child.exitCode !== null) return resolve()
    const timer = setTimeout(() => {
      try { child.kill('SIGKILL') } catch {}
      resolve()
    }, 3000)
    child.once('exit', () => {
      clearTimeout(timer)
      resolve()
    })
    try { child.kill('SIGTERM') } catch { resolve() }
  })
}

const pgPort = await freePort()
const containerName = `click-to-handler-bench-pg-${process.pid}`
let collectorProc = null
let apiProc = null

async function cleanup() {
  await stopChild(apiProc)
  await stopChild(collectorProc)
  try { execFileSync('docker', ['rm', '-f', containerName], { stdio: 'ignore' }) } catch {}
}

process.on('SIGINT', async () => { await cleanup(); process.exit(130) })
process.on('SIGTERM', async () => { await cleanup(); process.exit(143) })

try {
  console.log('Building MinimalApiSample (Debug) and ClickToHandler.Collector (Release)...')
  execFileSync(dotnetBin, ['build', path.join(repoRoot, 'samples/MinimalApiSample/MinimalApiSample.csproj'), '-c', 'Debug', '--nologo', '-v', 'q'], { stdio: 'inherit' })
  execFileSync(dotnetBin, ['build', path.join(repoRoot, 'src/ClickToHandler.Collector/ClickToHandler.Collector.csproj'), '-c', 'Release', '--nologo', '-v', 'q'], { stdio: 'inherit' })

  console.log(`Starting disposable Postgres 18 on 127.0.0.1:${pgPort}${syncCommitOff ? ' (synchronous_commit=off)' : ''}...`)
  execFileSync('docker', [
    'run', '--rm', '-d', '--name', containerName,
    '-p', `127.0.0.1:${pgPort}:5432`,
    '-e', 'POSTGRES_PASSWORD=postgres',
    '-e', 'POSTGRES_DB=shop',
    'postgres:18',
    ...(syncCommitOff ? ['-c', 'synchronous_commit=off'] : []),
  ], { stdio: 'ignore' })

  let pgReady = false
  for (let i = 0; i < 240; i++) {
    try {
      execFileSync('docker', ['exec', '-e', 'PGPASSWORD=postgres', containerName, 'psql', '-h', '127.0.0.1', '-U', 'postgres', '-d', 'shop', '-c', 'SELECT 1'], { stdio: 'ignore' })
      pgReady = true
      break
    } catch {
      await sleep(250)
    }
  }
  if (!pgReady) throw new Error(`Postgres did not become ready on 127.0.0.1:${pgPort}`)

  const sampleDll = path.join(repoRoot, 'samples/MinimalApiSample/bin/Debug/net10.0/MinimalApiSample.dll')
  const collectorDll = path.join(repoRoot, 'src/ClickToHandler.Collector/bin/Release/net10.0/ClickToHandler.Collector.dll')
  const connStr = `Host=127.0.0.1;Port=${pgPort};Database=shop;Username=postgres;Password=postgres`

  const collectorPort = await freePort()
  const closedPort = await freePort()

  // Start collector once for the "collector running" mode.
  collectorProc = spawn(dotnetBin, [collectorDll, '--urls', `http://127.0.0.1:${collectorPort}`, '--source-root', repoRoot], {
    stdio: 'ignore',
    env: { ...process.env, ASPNETCORE_ENVIRONMENT: 'Production', Logging__LogLevel__Default: 'Warning' },
  })
  await waitForHttp(collectorPort, '/api/info')

  const modes = [
    { key: 'disabled', label: 'click-to-handler disabled (baseline)', env: { ClickToHandler__Enabled: 'false' } },
    { key: 'running', label: 'click-to-handler + collector running', env: { ClickToHandler__Enabled: 'true', ClickToHandler__Endpoint: `http://127.0.0.1:${collectorPort}/v1/traces` } },
    { key: 'stopped', label: 'click-to-handler + collector stopped', env: { ClickToHandler__Enabled: 'true', ClickToHandler__Endpoint: `http://127.0.0.1:${closedPort}/v1/traces` } },
  ]

  const results = {
    disabled: { get: [], post: [] },
    running: { get: [], post: [] },
    stopped: { get: [], post: [] },
  }

  console.log(`Running ${rounds} interleaved rounds (${warmupCount} warmup + ${measureCount} measured requests per endpoint per mode)...`)
  for (let r = 0; r < rounds; r++) {
    // Rotate mode order each round to neutralize drift/background noise.
    const order = [modes[r % 3], modes[(r + 1) % 3], modes[(r + 2) % 3]]
    for (const mode of order) {
      const apiPort = await freePort()
      apiProc = spawn(dotnetBin, [sampleDll], {
        stdio: ['ignore', 'ignore', 'pipe'],
        env: {
          ...process.env,
          ASPNETCORE_ENVIRONMENT: 'Development',
          ASPNETCORE_URLS: `http://127.0.0.1:${apiPort}`,
          ConnectionStrings__Shop: connStr,
          Logging__LogLevel__Default: 'Warning',
          Logging__LogLevel__Microsoft_AspNetCore: 'Warning',
          ...mode.env,
        },
      })
      let stderr = ''
      apiProc.stderr.on('data', d => { stderr += d.toString() })
      try {
        await waitForHttp(apiPort, '/api/products', apiProc)
      } catch (e) {
        throw new Error(`${e.message}\n${stderr}`)
      }
      const agent = new http.Agent({ keepAlive: true, maxSockets: 1 })
      try {
        const getRes = await measureEndpoint(agent, apiPort, 'GET', '/api/products', null, warmupCount, measureCount)
        const postRes = await measureEndpoint(agent, apiPort, 'POST', '/api/orders', '{"sku":"KB-01","quantity":1}', warmupCount, measureCount)
        results[mode.key].get.push(getRes)
        results[mode.key].post.push(postRes)
        console.log(`  round ${r + 1} [${mode.key.padEnd(8)}] GET=${(getRes.medianUs / 1000).toFixed(3)} ms  POST=${(postRes.medianUs / 1000).toFixed(3)} ms`)
      } finally {
        agent.destroy()
        await stopChild(apiProc)
        apiProc = null
      }
    }
  }

  const median = arr => {
    const s = [...arr].sort((a, b) => a - b)
    const m = Math.floor(s.length / 2)
    return s.length % 2 ? s[m] : (s[m - 1] + s[m]) / 2
  }
  const summarize = (endpoint, key) => {
    const meds = results[key][endpoint].map(x => x.medianUs)
    const p95s = results[key][endpoint].map(x => x.p95Us)
    return {
      medianUs: median(meds),
      minUs: Math.min(...meds),
      maxUs: Math.max(...meds),
      p95Us: median(p95s),
    }
  }

  console.log('\n=== MinimalApiSample Per-Request Overhead Summary ===')
  for (const ep of ['get', 'post']) {
    const epLabel = ep === 'get' ? 'GET /api/products (1 SELECT)' : 'POST /api/orders (tx: SELECT + UPDATE + INSERT)'
    console.log(`\n${epLabel}:`)
    const base = summarize(ep, 'disabled')
    for (const mode of modes) {
      const s = summarize(ep, mode.key)
      const deltaUs = s.medianUs - base.medianUs
      const deltaStr = mode.key === 'disabled' ? 'baseline' : `${deltaUs >= 0 ? '+' : ''}${deltaUs.toFixed(1)} us (${deltaUs >= 0 ? '+' : ''}${(deltaUs / 1000).toFixed(3)} ms)`
      console.log(
        `  ${mode.label.padEnd(32)} median=${(s.medianUs / 1000).toFixed(3)} ms [${(s.minUs / 1000).toFixed(3)}..${(s.maxUs / 1000).toFixed(3)} ms]  p95=${(s.p95Us / 1000).toFixed(3)} ms  overhead=${deltaStr}`,
      )
    }
  }
} finally {
  await cleanup()
}
