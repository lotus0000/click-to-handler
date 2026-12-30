import { readFileSync } from 'node:fs'
import http from 'node:http'
import https from 'node:https'
import { join } from 'node:path'
import type { Plugin, ResolvedConfig, ViteDevServer } from 'vite'

export interface ClickToHandlerViteOptions {
  /** Collector base URL. Defaults to CLICK_TO_HANDLER_COLLECTOR or http://127.0.0.1:4318. */
  collector?: string
  /** Service name attached to browser spans. Defaults to "name" in the app's package.json. */
  serviceName?: string
  /** Requests started this long after a click or submit are linked heuristically (ms). */
  windowMs?: number
  /** Use button/link text as interaction labels. */
  textLabels?: boolean
  /** Cross-origin URL prefixes that may receive a traceparent header. */
  propagateTo?: string[]
}

const ENTRY_PATH = '@click-to-handler/init'
const VIRTUAL_ID = '\0click-to-handler:init'
const DEFAULT_COLLECTOR = 'http://127.0.0.1:4318'

/**
 * Vite dev-server plugin for click-to-handler.
 * Inactive in production builds, `vite preview`, and Vitest.
 */
export function clickToHandler(options: ClickToHandlerViteOptions = {}): Plugin {
  let base = '/'
  let serviceName = 'web'
  let targetUrl = new URL('/v1/traces', DEFAULT_COLLECTOR)
  let collectorOrigin = DEFAULT_COLLECTOR
  let warnedOffline = false

  return {
    name: 'click-to-handler',
    apply(_config, env) {
      return env.command === 'serve' && !env.isPreview && env.mode !== 'test' && !process.env.VITEST
    },
    config() {
      return {
        optimizeDeps: {
          include: ['click-to-handler/runtime'],
        },
      }
    },
    configResolved(resolved: ResolvedConfig) {
      base = normalizeBase(resolved.base)
      serviceName = options.serviceName?.trim() || readPackageName(resolved.root) || 'web'
      const rawCollector = options.collector?.trim() || process.env.CLICK_TO_HANDLER_COLLECTOR?.trim() || DEFAULT_COLLECTOR
      targetUrl = resolveCollectorTracesUrl(rawCollector)
      collectorOrigin = targetUrl.origin
    },
    resolveId(id) {
      if (id === `/${ENTRY_PATH}` || id === `${base}${ENTRY_PATH}` || id === VIRTUAL_ID) return VIRTUAL_ID
      return undefined
    },
    load(id) {
      if (id !== VIRTUAL_ID) return undefined
      const runtimeOptions: Record<string, unknown> = {
        collectorUrl: `${base}click-to-handler/v1/traces`,
        serviceName,
      }
      if (options.windowMs !== undefined) runtimeOptions.windowMs = options.windowMs
      if (options.textLabels !== undefined) runtimeOptions.textLabels = options.textLabels
      if (options.propagateTo !== undefined) runtimeOptions.propagateTo = options.propagateTo
      return `import { initClickToHandler } from 'click-to-handler/runtime'\ninitClickToHandler(${JSON.stringify(runtimeOptions)})\n`
    },
    transformIndexHtml() {
      return [
        {
          tag: 'script',
          attrs: { type: 'module', src: `${base}${ENTRY_PATH}` },
          injectTo: 'head-prepend',
        },
      ]
    },
    configureServer(server: ViteDevServer) {
      const ingestPath = `${base}click-to-handler/v1/traces`
      server.middlewares.use((req, res, next) => {
        if (req.url !== ingestPath) {
          next()
          return
        }
        if (req.method !== 'POST') {
          res.statusCode = 405
          res.setHeader('Allow', 'POST')
          res.end()
          return
        }
        forwardTraces(req, res, targetUrl, () => {
          if (warnedOffline) return
          warnedOffline = true
          server.config.logger.info(
            `[click-to-handler] Collector not reachable at ${collectorOrigin}; start it with \`click-to-handler\`.`,
          )
        })
      })
    },
  }
}

function normalizeBase(raw: string | undefined): string {
  if (!raw || !raw.startsWith('/')) return '/'
  return raw.endsWith('/') ? raw : `${raw}/`
}

function readPackageName(root: string): string | undefined {
  try {
    const parsed = JSON.parse(readFileSync(join(root, 'package.json'), 'utf8')) as { name?: unknown }
    return typeof parsed.name === 'string' && parsed.name.trim() ? parsed.name.trim() : undefined
  } catch {
    return undefined
  }
}

function resolveCollectorTracesUrl(raw: string): URL {
  const url = new URL(raw)
  if (url.protocol !== 'http:' && url.protocol !== 'https:') {
    throw new Error(`clickToHandler: collector must be an http(s) URL, got "${raw}".`)
  }
  const basePath = url.pathname.endsWith('/') ? url.pathname : `${url.pathname}/`
  return new URL('v1/traces', `${url.origin}${basePath}`)
}

function forwardTraces(
  req: http.IncomingMessage,
  res: http.ServerResponse,
  targetUrl: URL,
  onOffline: () => void,
): void {
  const transport = targetUrl.protocol === 'https:' ? https : http
  const headers: http.OutgoingHttpHeaders = {}
  if (typeof req.headers['content-type'] === 'string') headers['content-type'] = req.headers['content-type']
  if (typeof req.headers['content-encoding'] === 'string') headers['content-encoding'] = req.headers['content-encoding']
  if (typeof req.headers['content-length'] === 'string') headers['content-length'] = req.headers['content-length']

  let settled = false
  const replyOffline = () => {
    if (settled) return
    settled = true
    onOffline()
    req.unpipe(upstream)
    req.resume()
    if (!res.headersSent) {
      res.statusCode = 204
      res.end()
    }
  }

  const upstream = transport.request(
    {
      protocol: targetUrl.protocol,
      hostname: targetUrl.hostname,
      port: targetUrl.port || (targetUrl.protocol === 'https:' ? 443 : 80),
      path: targetUrl.pathname,
      method: 'POST',
      headers,
      timeout: 2000,
    },
    upstreamRes => {
      if (settled) {
        upstreamRes.resume()
        return
      }
      settled = true
      res.statusCode = upstreamRes.statusCode ?? 502
      const contentType = upstreamRes.headers['content-type']
      if (typeof contentType === 'string') res.setHeader('content-type', contentType)
      upstreamRes.pipe(res)
    },
  )

  upstream.on('timeout', () => {
    upstream.destroy()
    replyOffline()
  })
  upstream.on('error', () => {
    replyOffline()
  })
  req.on('aborted', () => {
    upstream.destroy()
  })
  res.on('close', () => {
    if (!res.writableEnded) upstream.destroy()
  })
  req.pipe(upstream)
}
