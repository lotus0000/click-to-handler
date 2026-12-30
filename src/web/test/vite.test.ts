// @vitest-environment node
/// <reference types="node" />
import { mkdtempSync, readdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import http from 'node:http'
import type { AddressInfo } from 'node:net'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { fileURLToPath } from 'node:url'
import { build, createLogger, createServer, preview, type ViteDevServer } from 'vite'
import { afterEach, describe, expect, it } from 'vitest'
import { clickToHandler, type ClickToHandlerViteOptions } from '../src/vite.js'

const srcDir = fileURLToPath(new URL('../src', import.meta.url))

const cleanups: Array<() => Promise<void> | void> = []

afterEach(async () => {
  while (cleanups.length > 0) {
    await cleanups.pop()!()
  }
})

function makeApp(pkgName = 'sample-react-app'): string {
  const dir = mkdtempSync(join(tmpdir(), 'cth-vite-test-'))
  cleanups.push(() => rmSync(dir, { recursive: true, force: true }))
  writeFileSync(join(dir, 'package.json'), JSON.stringify({ name: pkgName, private: true, type: 'module' }))
  writeFileSync(
    join(dir, 'index.html'),
    '<!doctype html><html><head><title>App</title></head><body><div id="root"></div><script type="module" src="/main.js"></script></body></html>',
  )
  writeFileSync(join(dir, 'main.js'), 'window.__app = true\n')
  return dir
}

interface FakeCollector {
  url: string
  requests: Array<{ method: string; url: string; contentType?: string; body: string }>
  close: () => Promise<void>
}

async function startFakeCollector(): Promise<FakeCollector> {
  const requests: FakeCollector['requests'] = []
  const server = http.createServer((req, res) => {
    const chunks: Buffer[] = []
    req.on('data', chunk => chunks.push(chunk as Buffer))
    req.on('end', () => {
      requests.push({
        method: req.method ?? '',
        url: req.url ?? '',
        contentType: req.headers['content-type'],
        body: Buffer.concat(chunks).toString('utf8'),
      })
      res.statusCode = 200
      res.setHeader('content-type', 'application/json')
      res.end('{"ok":true}')
    })
  })
  await new Promise<void>(resolve => server.listen(0, '127.0.0.1', resolve))
  const port = (server.address() as AddressInfo).port
  const close = () => new Promise<void>(resolve => server.close(() => resolve()))
  cleanups.push(close)
  return { url: `http://127.0.0.1:${port}`, requests, close }
}

/** Sends a raw HTTP request without client-side path normalization (so `..` and `%2f` reach the server intact). */
function rawRequest(port: number, method: string, path: string, body?: string, contentType = 'application/json'): Promise<{ status: number; headers: http.IncomingHttpHeaders; body: string }> {
  return new Promise((resolve, reject) => {
    const req = http.request(
      {
        hostname: '127.0.0.1',
        port,
        method,
        path,
        headers: body !== undefined ? { 'content-type': contentType, 'content-length': String(Buffer.byteLength(body)) } : undefined,
      },
      res => {
        const chunks: Buffer[] = []
        res.on('data', c => chunks.push(c as Buffer))
        res.on('end', () => resolve({ status: res.statusCode ?? 0, headers: res.headers, body: Buffer.concat(chunks).toString('utf8') }))
      },
    )
    req.on('error', reject)
    if (body !== undefined) req.write(body)
    req.end()
  })
}

async function startDevServer(root: string, options: ClickToHandlerViteOptions = {}, extra: { base?: string; logger?: ReturnType<typeof createLogger> } = {}): Promise<{ server: ViteDevServer; port: number }> {
  const prevVitest = process.env.VITEST
  delete process.env.VITEST
  try {
    const server = await createServer({
      root,
      base: extra.base ?? '/',
      mode: 'development',
      configFile: false,
      logLevel: extra.logger ? 'info' : 'silent',
      customLogger: extra.logger,
      server: { host: '127.0.0.1', port: 0 },
      resolve: {
        alias: [
          { find: /^click-to-handler\/runtime$/, replacement: join(srcDir, 'runtime.ts') },
          { find: /^click-to-handler$/, replacement: join(srcDir, 'index.ts') },
        ],
      },
      plugins: [clickToHandler(options)],
    })
    await server.listen()
    cleanups.push(() => server.close())
    const port = (server.httpServer!.address() as AddressInfo).port
    return { server, port }
  } finally {
    if (prevVitest !== undefined) process.env.VITEST = prevVitest
  }
}

describe('click-to-handler/vite plugin', () => {
  it('is inactive during Vitest, production builds, and vite preview', async () => {
    const plugin = clickToHandler()
    const apply = plugin.apply as (config: unknown, env: { command: string; mode: string; isPreview?: boolean }) => boolean
    expect(apply({}, { command: 'serve', mode: 'test' })).toBe(false)
    expect(apply({}, { command: 'serve', mode: 'development' })).toBe(false) // process.env.VITEST is set here
    expect(apply({}, { command: 'build', mode: 'production' })).toBe(false)
    expect(apply({}, { command: 'serve', mode: 'production', isPreview: true })).toBe(false)

    // Production build contains nothing from click-to-handler.
    const root = makeApp('prod-check-app')
    const outDir = join(root, 'dist')
    const prevNodeEnv = process.env.NODE_ENV
    const prevVitest = process.env.VITEST
    process.env.NODE_ENV = 'production'
    delete process.env.VITEST
    try {
      await build({
        root,
        mode: 'production',
        configFile: false,
        logLevel: 'silent',
        plugins: [clickToHandler()],
        build: { outDir, emptyOutDir: true },
      })
    } finally {
      process.env.NODE_ENV = prevNodeEnv
      if (prevVitest !== undefined) process.env.VITEST = prevVitest
    }

    const html = readFileSync(join(outDir, 'index.html'), 'utf8')
    expect(html).not.toContain('click-to-handler')
    const js = readdirSync(join(outDir, 'assets')).filter(f => f.endsWith('.js')).map(f => readFileSync(join(outDir, 'assets', f), 'utf8')).join('\n')
    expect(js).not.toMatch(/traceparent|click-to-handler|4318/)

    // vite preview must not forward to the collector either.
    const collector = await startFakeCollector()
    const prevVitest2 = process.env.VITEST
    delete process.env.VITEST
    let previewServer: Awaited<ReturnType<typeof preview>>
    try {
      previewServer = await preview({
        root,
        configFile: false,
        logLevel: 'silent',
        preview: { host: '127.0.0.1', port: 0 },
        build: { outDir },
        plugins: [clickToHandler({ collector: collector.url })],
      })
    } finally {
      if (prevVitest2 !== undefined) process.env.VITEST = prevVitest2
    }
    cleanups.push(() => new Promise<void>(resolve => previewServer.httpServer.close(() => resolve())))
    const previewPort = (previewServer.httpServer.address() as AddressInfo).port
    await rawRequest(previewPort, 'POST', '/click-to-handler/v1/traces', '{"resourceSpans":[]}')
    expect(collector.requests).toHaveLength(0)
  }, 60_000)

  it('injects the init module before app code and defaults serviceName from package.json', async () => {
    const collector = await startFakeCollector()
    const root = makeApp('my-shop-frontend')
    const { port } = await startDevServer(root, {
      collector: collector.url,
      windowMs: 1500,
      textLabels: false,
      propagateTo: ['https://api.example.test'],
    })

    const htmlRes = await rawRequest(port, 'GET', '/')
    expect(htmlRes.status).toBe(200)
    const initIndex = htmlRes.body.indexOf('/@click-to-handler/init')
    const mainIndex = htmlRes.body.indexOf('/main.js')
    expect(initIndex).toBeGreaterThan(-1)
    expect(mainIndex).toBeGreaterThan(initIndex)

    const plugin = clickToHandler()
    const configHook = plugin.config as (() => { optimizeDeps?: { include?: string[] } }) | undefined
    expect(configHook?.().optimizeDeps?.include).toContain('click-to-handler/runtime')

    const modRes = await rawRequest(port, 'GET', '/@click-to-handler/init')
    expect(modRes.status).toBe(200)
    expect(modRes.body).toContain('initClickToHandler(')
    expect(modRes.body).toContain('"serviceName":"my-shop-frontend"')
    expect(modRes.body).toContain('"collectorUrl":"/click-to-handler/v1/traces"')
    expect(modRes.body).toContain('"windowMs":1500')
    expect(modRes.body).toContain('"textLabels":false')
    expect(modRes.body).toContain('"propagateTo":["https://api.example.test"]')
  }, 60_000)

  it('forwards only exact POST <base>click-to-handler/v1/traces and blocks traversal, encoded slashes and other methods', async () => {
    const collector = await startFakeCollector()
    const root = makeApp()
    const { port } = await startDevServer(root, { collector: collector.url })

    // Allowed exact POST succeeds and forwards to collector /v1/traces.
    const ok = await rawRequest(port, 'POST', '/click-to-handler/v1/traces', '{"resourceSpans":[]}')
    expect(ok.status).toBe(200)
    expect(ok.body).toBe('{"ok":true}')
    expect(collector.requests).toHaveLength(1)
    expect(collector.requests[0]).toMatchObject({ method: 'POST', url: '/v1/traces', body: '{"resourceSpans":[]}' })

    // Different methods on the exact path return 405 and never reach the collector.
    for (const method of ['GET', 'PUT', 'DELETE', 'PATCH', 'HEAD']) {
      const res = await rawRequest(port, method, '/click-to-handler/v1/traces')
      expect(res.status, method).toBe(405)
    }

    // Other paths, traversal tricks, encoded slashes, trailing slash, and query strings must never reach the collector.
    const blocked = [
      ['GET', '/click-to-handler/api/session'],
      ['POST', '/click-to-handler/api/session'],
      ['POST', '/click-to-handler/api/open'],
      ['GET', '/click-to-handler/api/traces'],
      ['POST', '/click-to-handler/v1/traces/'],
      ['POST', '/click-to-handler/v1/traces?foo=1'],
      ['POST', '/click-to-handler/v1/traces/../../api/session'],
      ['POST', '/click-to-handler/v1/traces/../..'],
      ['POST', '/click-to-handler/v1/traces/%2e%2e/%2e%2e/api/session'],
      ['POST', '/click-to-handler/v1/traces%2f..%2f..%2fapi%2fsession'],
      ['POST', '/click-to-handler/v1/traces%2F..%2F..%2Fapi%2Fopen'],
      ['POST', '/click-to-handler/v1/..%2fv1/traces'],
      ['POST', '/click-to-handler/v1/../v1/traces'],
    ] as const

    for (const [method, path] of blocked) {
      await rawRequest(port, method, path, method === 'POST' ? '{}' : undefined)
    }
    expect(collector.requests).toHaveLength(1)
  }, 60_000)

  it('respects Vite base path and CLICK_TO_HANDLER_COLLECTOR env var', async () => {
    const collector = await startFakeCollector()
    const root = makeApp('proxied-app')
    const prevEnv = process.env.CLICK_TO_HANDLER_COLLECTOR
    process.env.CLICK_TO_HANDLER_COLLECTOR = collector.url
    try {
      const { port } = await startDevServer(root, {}, { base: '/absproxy/5173/' })

      const htmlRes = await rawRequest(port, 'GET', '/absproxy/5173/')
      expect(htmlRes.status).toBe(200)
      expect(htmlRes.body).toContain('src="/absproxy/5173/@click-to-handler/init"')
      expect(htmlRes.body).not.toContain('/absproxy/5173/absproxy/5173/')

      const modRes = await rawRequest(port, 'GET', '/absproxy/5173/@click-to-handler/init')
      expect(modRes.status).toBe(200)
      expect(modRes.body).toContain('"collectorUrl":"/absproxy/5173/click-to-handler/v1/traces"')

      // Unprefixed path must not forward when base is set.
      await rawRequest(port, 'POST', '/click-to-handler/v1/traces', '{"resourceSpans":[]}')
      expect(collector.requests).toHaveLength(0)

      // Base-prefixed path forwards to collector /v1/traces.
      const res = await rawRequest(port, 'POST', '/absproxy/5173/click-to-handler/v1/traces', '{"resourceSpans":[]}')
      expect(res.status).toBe(200)
      expect(collector.requests).toHaveLength(1)
    } finally {
      if (prevEnv === undefined) delete process.env.CLICK_TO_HANDLER_COLLECTOR
      else process.env.CLICK_TO_HANDLER_COLLECTOR = prevEnv
    }
  }, 60_000)

  it('stays quiet when no collector is running and prints one friendly line naming click-to-handler', async () => {
    // Grab an unused loopback port by binding and closing immediately.
    const probe = http.createServer()
    await new Promise<void>(resolve => probe.listen(0, '127.0.0.1', resolve))
    const closedPort = (probe.address() as AddressInfo).port
    await new Promise<void>(resolve => probe.close(() => resolve()))

    const infos: string[] = []
    const errors: string[] = []
    const logger = createLogger('info')
    logger.info = msg => { infos.push(msg) }
    logger.warn = msg => { errors.push(msg) }
    logger.error = msg => { errors.push(msg) }

    const root = makeApp()
    const { port } = await startDevServer(root, { collector: `http://127.0.0.1:${closedPort}` }, { logger })

    const r1 = await rawRequest(port, 'POST', '/click-to-handler/v1/traces', '{"resourceSpans":[]}')
    const r2 = await rawRequest(port, 'POST', '/click-to-handler/v1/traces', '{"resourceSpans":[]}')
    const r3 = await rawRequest(port, 'POST', '/click-to-handler/v1/traces', '{"resourceSpans":[]}')
    expect([r1.status, r2.status, r3.status]).toEqual([204, 204, 204])
    expect(errors).toEqual([])
    const offlineMessages = infos.filter(m => m.includes('click-to-handler'))
    expect(offlineMessages).toHaveLength(1)
    expect(offlineMessages[0]).toContain('click-to-handler')
  }, 60_000)
})
