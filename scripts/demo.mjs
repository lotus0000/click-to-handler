#!/usr/bin/env node
// The "Create Order" demo with real processes: Postgres in Docker (a dependency of the sample only — click-to-handler needs
// no Docker), the collector, MinimalApiSample and its React app. Ctrl+C stops everything.
//
//   node scripts/demo.mjs
//   CLICK_TO_HANDLER_PUBLIC_BASE=https://code.example.com/absproxy node scripts/demo.mjs
//   node scripts/demo.mjs --check

import { execFile, spawn } from 'node:child_process'
import fs from 'node:fs'
import net from 'node:net'
import path from 'node:path'
import { fileURLToPath } from 'node:url'
import { promisify } from 'node:util'
import { buildViewer, findExecutableOnPath, resolveNpmCommand } from './build-viewer.mjs'

const execFileAsync = promisify(execFile)
const isWindows = process.platform === 'win32'
const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..')

function fail(message) {
  console.error(`demo: ${message}`)
  process.exit(1)
}

function parseArgs(argv) {
  let check = false
  for (const arg of argv) {
    if (arg === '--check') {
      check = true
    } else if (arg === '-h' || arg === '--help') {
      console.log(`Usage: node scripts/demo.mjs [--check]

Starts the click-to-handler demo (Postgres in Docker, the collector, MinimalApiSample, and its React app).
Ctrl+C stops all started processes and the Postgres container.

Options:
  --check    Start the demo, verify the endpoints and proxy, and stop cleanly.

Environment variables:
  COLLECTOR_PORT                Collector/viewer port (default: 4318)
  API_PORT                      Sample API port (default: 5180)
  WEB_PORT                      Sample web app port (default: 5181)
  DB_PORT                       Sample Postgres port (default: 55433)
  CLICK_TO_HANDLER_PUBLIC_BASE  Optional proxy base URL (e.g. https://code.example.com/absproxy)`)
      process.exit(0)
    } else {
      fail(`unknown option "${arg}" (use --check or --help)`)
    }
  }
  return { check }
}

function parsePort(envName, fallback) {
  const raw = process.env[envName]
  const value = raw === undefined || raw === '' ? fallback : Number(raw)
  if (!Number.isInteger(value) || value < 1 || value > 65535) {
    fail(`${envName} must be an integer between 1 and 65535 (got "${raw}")`)
  }
  return value
}

function checkNodeVersion() {
  const [major, minor] = process.versions.node.split('.').map(Number)
  if (major < 22 || (major === 22 && minor < 12)) {
    fail(`Node 22.12+ (22 or 24 LTS) is required (found v${process.versions.node}); install it from https://nodejs.org/`)
  }
}

function readRequiredDotnetSdk() {
  try {
    const globalJson = JSON.parse(fs.readFileSync(path.join(root, 'global.json'), 'utf8'))
    return globalJson?.sdk?.version || '10.0'
  } catch {
    return '10.0'
  }
}

async function resolveDotnet(env) {
  const requiredSdk = readRequiredDotnetSdk()
  let dotnetBin = findExecutableOnPath('dotnet', env.PATH)
  if (!dotnetBin && env.DOTNET_ROOT) {
    const candidate = path.join(env.DOTNET_ROOT, isWindows ? 'dotnet.exe' : 'dotnet')
    if (fs.existsSync(candidate)) dotnetBin = candidate
  }
  if (!dotnetBin) {
    fail(`.NET 10 SDK (${requiredSdk} or newer) is missing; install it from https://dot.net/download`)
  }

  const nextEnv = { ...env }
  if (!nextEnv.DOTNET_ROOT) {
    try {
      const realDir = path.dirname(fs.realpathSync(dotnetBin))
      if (fs.existsSync(path.join(realDir, 'sdk')) || fs.existsSync(path.join(realDir, 'host'))) {
        nextEnv.DOTNET_ROOT = realDir
      }
    } catch {
      // keep unset if realpath fails
    }
  }

  try {
    const { stdout } = await execFileAsync(dotnetBin, ['--version'], {
      cwd: root,
      env: nextEnv,
      timeout: 15_000,
      windowsHide: true,
    })
    const version = stdout.trim()
    const major = Number(version.split('.')[0])
    if (!Number.isInteger(major) || major < 10) {
      fail(`.NET 10 SDK (${requiredSdk} or newer) is required (found ${version || 'unknown'}); install it from https://dot.net/download`)
    }
  } catch {
    fail(`.NET 10 SDK (${requiredSdk} or newer) is missing or incompatible with global.json; install it from https://dot.net/download`)
  }

  return { dotnetBin, env: nextEnv }
}

async function resolveDocker(env) {
  const dockerBin = findExecutableOnPath('docker', env.PATH)
  if (!dockerBin) {
    fail('Docker is missing (needed for the sample Postgres database); install it from https://docs.docker.com/get-docker/')
  }
  try {
    await execFileAsync(dockerBin, ['info', '--format', '{{.ServerVersion}}'], {
      env,
      timeout: 15_000,
      windowsHide: true,
    })
  } catch {
    fail('Docker is not running (needed for the sample Postgres database); start Docker Desktop or the Docker daemon and retry')
  }
  return dockerBin
}

function canConnectLoopback(port) {
  return new Promise((resolve) => {
    const socket = net.createConnection({ port, host: '127.0.0.1' })
    const done = (connected) => {
      socket.removeAllListeners()
      socket.destroy()
      resolve(connected)
    }
    socket.setTimeout(500)
    socket.once('connect', () => done(true))
    socket.once('timeout', () => done(false))
    socket.once('error', () => done(false))
  })
}

function canBindLoopback(port) {
  return new Promise((resolve) => {
    const server = net.createServer()
    server.unref()
    server.once('error', () => resolve(false))
    server.listen({ port, host: '127.0.0.1', exclusive: true }, () => {
      server.close(() => resolve(true))
    })
  })
}

async function isPortFree(port) {
  // Check both connect and bind: on macOS, binding 127.0.0.1 can succeed even when another process listens on 0.0.0.0.
  if (await canConnectLoopback(port)) return false
  return canBindLoopback(port)
}

function abortableSleep(ms, signal) {
  if (signal.aborted) return Promise.reject(new AbortError())
  return new Promise((resolve, reject) => {
    const onAbort = () => {
      clearTimeout(timer)
      reject(new AbortError())
    }
    const timer = setTimeout(() => {
      signal.removeEventListener('abort', onAbort)
      resolve()
    }, ms)
    signal.addEventListener('abort', onAbort, { once: true })
  })
}

class AbortError extends Error {
  constructor() {
    super('Aborted')
    this.name = 'AbortError'
  }
}

function isAbortError(err) {
  return err?.name === 'AbortError' || err?.code === 'ABORT_ERR'
}

function isProcessGroupAlive(pid) {
  try {
    process.kill(-pid, 0)
    return true
  } catch {
    return false
  }
}

async function stopChildTree(child) {
  if (!child.pid) return
  if (isWindows) {
    try {
      await execFileAsync('taskkill', ['/PID', String(child.pid), '/T', '/F'], {
        timeout: 10_000,
        windowsHide: true,
      })
    } catch {
      // process already exited
    }
    return
  }

  try {
    process.kill(-child.pid, 'SIGTERM')
  } catch {
    return
  }

  const deadline = Date.now() + 3000
  while (Date.now() < deadline) {
    if (!isProcessGroupAlive(child.pid)) return
    await new Promise((r) => setTimeout(r, 100))
  }
  try {
    process.kill(-child.pid, 'SIGKILL')
  } catch {
    // already gone
  }
}

async function main() {
  const { check } = parseArgs(process.argv.slice(2))

  // 1. Prerequisite checks (before building or starting anything).
  checkNodeVersion()
  const npm = resolveNpmCommand()
  if (!npm) {
    fail('npm is missing; install Node 22 or 24 LTS from https://nodejs.org/')
  }

  const collectorPort = parsePort('COLLECTOR_PORT', 4318)
  const apiPort = parsePort('API_PORT', 5180)
  const webPort = parsePort('WEB_PORT', 5181)
  const dbPort = parsePort('DB_PORT', 55433)

  const portEntries = [
    ['COLLECTOR_PORT', collectorPort],
    ['API_PORT', apiPort],
    ['WEB_PORT', webPort],
    ['DB_PORT', dbPort],
  ]
  const seenPorts = new Map()
  for (const [name, port] of portEntries) {
    if (seenPorts.has(port)) {
      fail(`${name} and ${seenPorts.get(port)} cannot use the same port (${port})`)
    }
    seenPorts.set(port, name)
  }

  const rawBase = (process.env.CLICK_TO_HANDLER_PUBLIC_BASE || '').replace(/\/+$/, '')
  let webPublic = ''
  let webPath = '/'
  if (rawBase) {
    try {
      const parsed = new URL(`${rawBase}/${webPort}/`)
      if (parsed.protocol !== 'http:' && parsed.protocol !== 'https:') {
        throw new Error('bad protocol')
      }
      webPublic = `${rawBase}/${webPort}/`
      webPath = parsed.pathname.endsWith('/') ? parsed.pathname : `${parsed.pathname}/`
    } catch {
      fail(`CLICK_TO_HANDLER_PUBLIC_BASE must be a valid http(s) URL (got "${rawBase}")`)
    }
  }

  const { dotnetBin, env: baseEnv } = await resolveDotnet(process.env)
  const dockerBin = await resolveDocker(baseEnv)

  for (const [name, port] of portEntries) {
    if (!(await isPortFree(port))) {
      fail(`port ${port} (${name}) is already in use; stop the process using it or set ${name} to a free port`)
    }
  }

  // 2. Lifecycle tracking and Ctrl+C handling.
  const shutdownController = new AbortController()
  const { signal } = shutdownController
  const activeChildren = new Set()
  const trackedPids = new Set()
  const dbContainer = `click-to-handler-demo-db-${dbPort}`
  let dbStarted = false
  let cleanupPromise = null
  let exitSignal = null

  async function cleanup() {
    if (cleanupPromise) return cleanupPromise
    cleanupPromise = (async () => {
      shutdownController.abort()
      const pids = new Set([...trackedPids, ...[...activeChildren].map((c) => c.pid).filter(Boolean)])
      await Promise.all([...pids].map((pid) => stopChildTree({ pid })))
      if (dbStarted) {
        try {
          await execFileAsync(dockerBin, ['stop', '-t', '3', dbContainer], {
            env: baseEnv,
            timeout: 15_000,
            windowsHide: true,
          })
        } catch {
          // container may not have finished starting or may already be gone
        }
        try {
          await execFileAsync(dockerBin, ['rm', '-f', dbContainer], {
            env: baseEnv,
            timeout: 10_000,
            windowsHide: true,
          })
        } catch {
          // already removed via --rm
        }
      }
    })()
    return cleanupPromise
  }

  function handleSignal(sig) {
    if (!exitSignal) exitSignal = sig
    shutdownController.abort()
  }

  process.on('SIGINT', () => handleSignal('SIGINT'))
  process.on('SIGTERM', () => handleSignal('SIGTERM'))
  if (!isWindows) {
    process.on('SIGHUP', () => handleSignal('SIGHUP'))
  }

  function spawnTracked(command, args, options = {}) {
    if (signal.aborted) throw new AbortError()
    const child = spawn(command, args, {
      cwd: options.cwd ?? root,
      env: options.env ?? baseEnv,
      stdio: options.stdio ?? 'ignore',
      detached: !isWindows,
      shell: false,
      windowsHide: true,
    })
    activeChildren.add(child)
    if (child.pid && options.keepPidForCleanup) {
      trackedPids.add(child.pid)
    }
    child.once('exit', () => {
      activeChildren.delete(child)
    })
    if (signal.aborted) {
      void stopChildTree(child)
      throw new AbortError()
    }
    return child
  }

  function runLogged(command, args, { cwd = root, env = baseEnv, logFd }) {
    return new Promise((resolve, reject) => {
      let child
      try {
        child = spawnTracked(command, args, {
          cwd,
          env,
          stdio: ['ignore', logFd, logFd],
        })
      } catch (err) {
        reject(err)
        return
      }
      const onAbort = () => {
        void stopChildTree(child).finally(() => reject(new AbortError()))
      }
      signal.addEventListener('abort', onAbort, { once: true })
      child.once('error', (err) => {
        signal.removeEventListener('abort', onAbort)
        reject(err)
      })
      child.once('close', (code, sig) => {
        signal.removeEventListener('abort', onAbort)
        if (signal.aborted) {
          reject(new AbortError())
        } else if (code === 0) {
          resolve()
        } else {
          reject(new Error(`${path.basename(command)} exited with ${sig ? `signal ${sig}` : `code ${code}`}`))
        }
      })
    })
  }

  function runCapture(command, args, { cwd = root, env = baseEnv } = {}) {
    return new Promise((resolve, reject) => {
      let child
      try {
        child = spawnTracked(command, args, {
          cwd,
          env,
          stdio: ['ignore', 'pipe', 'pipe'],
        })
      } catch (err) {
        reject(err)
        return
      }
      let stdout = ''
      let stderr = ''
      child.stdout?.on('data', (chunk) => { stdout += chunk })
      child.stderr?.on('data', (chunk) => { stderr += chunk })
      const onAbort = () => {
        void stopChildTree(child).finally(() => reject(new AbortError()))
      }
      signal.addEventListener('abort', onAbort, { once: true })
      child.once('error', (err) => {
        signal.removeEventListener('abort', onAbort)
        reject(err)
      })
      child.once('close', (code, sig) => {
        signal.removeEventListener('abort', onAbort)
        if (signal.aborted) {
          reject(new AbortError())
        } else if (code === 0) {
          resolve({ stdout, stderr })
        } else {
          const detail = stderr.trim() || stdout.trim()
          reject(new Error(`${path.basename(command)} exited with ${sig ? `signal ${sig}` : `code ${code}`}${detail ? `: ${detail}` : ''}`))
        }
      })
    })
  }

  function startService(logPath, command, args, options = {}) {
    const fd = fs.openSync(logPath, 'w')
    try {
      const child = spawnTracked(command, args, {
        ...options,
        keepPidForCleanup: true,
        stdio: ['ignore', fd, fd],
      })
      let exited = null
      child.once('exit', (code, sig) => {
        exited = { code, sig }
      })
      return { child, logPath, getExited: () => exited }
    } finally {
      fs.closeSync(fd)
    }
  }

  async function waitForHttp(url, label, service, logsDir) {
    const deadline = Date.now() + 180_000
    while (Date.now() < deadline) {
      if (signal.aborted) throw new AbortError()
      const exited = service.getExited()
      if (exited) {
        throw new Error(`${label} exited early (code ${exited.code ?? exited.sig}); see ${service.logPath}`)
      }
      try {
        const res = await fetch(url, {
          signal: AbortSignal.any([signal, AbortSignal.timeout(2000)]),
        })
        if (res.ok) return
      } catch (err) {
        if (signal.aborted) throw new AbortError()
      }
      await abortableSleep(500, signal)
    }
    throw new Error(`${label} did not start; see ${logsDir}`)
  }

  const logsDir = path.join(root, 'artifacts', 'demo-logs')
  fs.mkdirSync(logsDir, { recursive: true })

  let exitCode = 0
  try {
    // 3. Build the viewer and browser packages.
    console.log('demo: building the viewer and the browser package...')
    const buildLogPath = path.join(logsDir, 'build.log')
    const buildLogFd = fs.openSync(buildLogPath, 'w')
    try {
      const runForBuild = (command, args, options) => runLogged(command, args, {
        cwd: options.cwd,
        env: options.env,
        logFd: buildLogFd,
      })
      await buildViewer({ root, env: baseEnv, runCommand: runForBuild, quiet: true })
      await runLogged(npm.command, [...npm.prefixArgs, 'ci', '--silent'], {
        cwd: path.join(root, 'src', 'web'),
        env: baseEnv,
        logFd: buildLogFd,
      })
      await runLogged(npm.command, [...npm.prefixArgs, 'run', 'build', '--silent'], {
        cwd: path.join(root, 'src', 'web'),
        env: baseEnv,
        logFd: buildLogFd,
      })
      await runLogged(npm.command, [...npm.prefixArgs, 'ci', '--silent'], {
        cwd: path.join(root, 'samples', 'MinimalApiSample.Web'),
        env: baseEnv,
        logFd: buildLogFd,
      })
    } catch (err) {
      if (isAbortError(err)) throw err
      throw new Error(`build failed (${err.message}); see ${buildLogPath}`)
    } finally {
      fs.closeSync(buildLogFd)
    }

    // 4. Start Postgres in Docker (one container per database port).
    console.log(`demo: starting Postgres for the sample (Docker, port ${dbPort})...`)
    let hasPostgresImage = false
    try {
      await runCapture(dockerBin, ['image', 'inspect', 'postgres:18'])
      hasPostgresImage = true
    } catch (err) {
      if (isAbortError(err)) throw err
    }
    if (!hasPostgresImage) {
      console.log('demo: pulling postgres:18 for the first time (~170 MB download, ~690 MB on disk); this may take a minute...')
    }
    try {
      await runCapture(dockerBin, ['rm', '-f', dbContainer])
    } catch (err) {
      if (isAbortError(err)) throw err
    }

    dbStarted = true
    await runCapture(dockerBin, [
      'run', '-d', '--rm',
      '--name', dbContainer,
      '-p', `127.0.0.1:${dbPort}:5432`,
      '-e', 'POSTGRES_USER=click_to_handler',
      '-e', 'POSTGRES_PASSWORD=click-to-handler-demo',
      '-e', 'POSTGRES_DB=click_to_handler_demo',
      'postgres:18',
    ])

    let dbReady = false
    for (let attempt = 0; attempt < 120; attempt++) {
      if (signal.aborted) throw new AbortError()
      try {
        // Over TCP: the server that only prepares the first start answers on the socket alone and stops again.
        await runCapture(dockerBin, [
          'exec', '-e', 'PGPASSWORD=click-to-handler-demo', dbContainer,
          'psql', '-h', '127.0.0.1', '-U', 'click_to_handler', '-d', 'click_to_handler_demo', '-c', 'select 1',
        ])
        dbReady = true
        break
      } catch (err) {
        if (isAbortError(err)) throw err
      }
      await abortableSleep(500, signal)
    }
    if (!dbReady) {
      throw new Error(`Postgres did not become ready on port ${dbPort}`)
    }

    // 5. Start the collector, sample API, and sample web app.
    const collectorArgs = [
      'run', '--project', path.join(root, 'src', 'ClickToHandler.Collector'), '--',
      '--urls', `http://127.0.0.1:${collectorPort}`,
      '--source-root', path.join(root, 'samples'),
    ]
    if (rawBase) {
      collectorArgs.push('--public-url', `${rawBase}/${collectorPort}/`)
    }

    const webSampleDir = path.join(root, 'samples', 'MinimalApiSample.Web')
    const viteBin = path.join(webSampleDir, 'node_modules', 'vite', 'bin', 'vite.js')
    if (!fs.existsSync(viteBin)) {
      throw new Error(`Vite binary not found at ${viteBin}`)
    }

    console.log('demo: starting the collector, the sample API and the sample web app...')
    const collectorService = startService(path.join(logsDir, 'collector.log'), dotnetBin, collectorArgs, {
      env: baseEnv,
    })
    const apiService = startService(path.join(logsDir, 'api.log'), dotnetBin, [
      'run', '--project', path.join(root, 'samples', 'MinimalApiSample'), '--no-launch-profile',
    ], {
      env: {
        ...baseEnv,
        ASPNETCORE_URLS: `http://127.0.0.1:${apiPort}`,
        ASPNETCORE_ENVIRONMENT: 'Development',
        ConnectionStrings__Shop: `Host=127.0.0.1;Port=${dbPort};Database=click_to_handler_demo;Username=click_to_handler;Password=click-to-handler-demo`,
        ClickToHandler__Endpoint: `http://127.0.0.1:${collectorPort}/v1/traces`,
      },
    })
    const webService = startService(path.join(logsDir, 'web.log'), process.execPath, [
      viteBin, '--port', String(webPort), '--strictPort', '--host', '127.0.0.1',
    ], {
      cwd: webSampleDir,
      env: {
        ...baseEnv,
        DEV_PUBLIC_URL: webPublic,
        SAMPLE_API: `http://127.0.0.1:${apiPort}`,
        CLICK_TO_HANDLER_COLLECTOR: `http://127.0.0.1:${collectorPort}`,
      },
    })

    await Promise.all([
      waitForHttp(`http://127.0.0.1:${collectorPort}/api/info`, 'the collector', collectorService, logsDir),
      waitForHttp(`http://127.0.0.1:${apiPort}/api/products`, 'the sample API', apiService, logsDir),
      waitForHttp(`http://127.0.0.1:${webPort}${webPath}`, 'the sample web app', webService, logsDir),
    ])

    const appUrl = webPublic || `http://127.0.0.1:${webPort}/`
    const viewerUrl = rawBase ? `${rawBase}/${collectorPort}/` : `http://127.0.0.1:${collectorPort}/`
    console.log('')
    console.log(`  Window A — the app:     ${appUrl}`)
    console.log(`  Window B — the viewer:  ${viewerUrl}`)
    console.log('')
    console.log(`  Click "Create Order" in window A and watch window B. Logs: ${logsDir}`)

    if (check) {
      const productsRes = await fetch(`http://127.0.0.1:${webPort}${webPath}api/products`, { signal })
      const productsBody = await productsRes.text()
      if (!productsRes.ok || !productsBody.includes('KB-01')) {
        throw new Error(`check failed: sample API via web proxy returned HTTP ${productsRes.status}`)
      }

      const viewerRes = await fetch(`http://127.0.0.1:${collectorPort}/`, { signal })
      const viewerBody = await viewerRes.text()
      if (!viewerRes.ok || !viewerBody.includes('<div id="root">')) {
        throw new Error(`check failed: viewer returned HTTP ${viewerRes.status}`)
      }

      const traceRes = await fetch(`http://127.0.0.1:${webPort}${webPath}click-to-handler/v1/traces`, {
        method: 'POST',
        headers: { 'content-type': 'application/json' },
        body: '{"resourceSpans":[]}',
        signal,
      })
      if (!traceRes.ok) {
        throw new Error(`check failed: OTLP proxy returned HTTP ${traceRes.status}`)
      }

      console.log('demo: check passed')
    } else {
      const services = [
        ['the collector', collectorService],
        ['the sample API', apiService],
        ['the sample web app', webService],
      ]
      await new Promise((resolve, reject) => {
        const onAbort = () => resolve()
        if (signal.aborted) {
          resolve()
          return
        }
        signal.addEventListener('abort', onAbort, { once: true })
        for (const [label, svc] of services) {
          svc.child.once('exit', (code, sig) => {
            if (!signal.aborted) {
              signal.removeEventListener('abort', onAbort)
              reject(new Error(`${label} stopped unexpectedly (code ${code ?? sig}); see ${svc.logPath}`))
            }
          })
        }
      })
    }
  } catch (err) {
    if (isAbortError(err)) {
      exitCode = exitSignal === 'SIGTERM' ? 143 : 130
    } else {
      console.error(`demo: ${err.message}`)
      exitCode = 1
    }
  } finally {
    await cleanup()
  }

  process.exit(exitCode)
}

main()
