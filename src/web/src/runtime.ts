// Development only. Load it with `if (import.meta.env.DEV) void import('click-to-handler/runtime').then(...)`
// so production builds never contain it.
import { ROOT_CONTEXT, SpanKind, SpanStatusCode, trace, type Span } from '@opentelemetry/api'
import { W3CTraceContextPropagator } from '@opentelemetry/core'
import { OTLPTraceExporter } from '@opentelemetry/exporter-trace-otlp-http'
import { resourceFromAttributes } from '@opentelemetry/resources'
import { BatchSpanProcessor, SimpleSpanProcessor, type SpanExporter } from '@opentelemetry/sdk-trace-base'
import { WebTracerProvider } from '@opentelemetry/sdk-trace-web'
import { labelOf } from './labels.js'
import { setRuntime, type AxiosLikeConfig, type InteractionHandle, type Runtime } from './registry.js'

const axiosSpan = Symbol('click_to_handler.axiosSpan')

export interface ClickToHandlerOptions {
  /** OTLP/HTTP traces URL of the collector; may be relative to the page (e.g. a dev-server proxy path). */
  collectorUrl: string
  serviceName: string
  /** Requests started this long after a click/submit are linked to it heuristically. Default 1000 ms. */
  windowMs?: number
  /**
   * Cross-origin URLs (prefix or RegExp) that may receive a traceparent header. Same-origin always may. Requests to other
   * origins on this computer are recorded without it.
   */
  propagateTo?: Array<string | RegExp>
  /** Use button/link text as interaction labels. Default true. */
  textLabels?: boolean
  /** Test hook: export synchronously to this exporter instead of OTLP. */
  exporter?: SpanExporter
}

export interface ClickToHandlerHandle {
  readonly collectorUrl: string
  shutdown(): Promise<void>
}

type Fetch = typeof fetch
interface Handle extends InteractionHandle {
  readonly span: Span
}

let active: ClickToHandlerHandle | undefined

export function initClickToHandler(options: ClickToHandlerOptions): ClickToHandlerHandle {
  if (active) return active

  const collectorUrl = new URL(options.collectorUrl, location.href).href
  const propagateTo = options.propagateTo ?? []
  const processor = options.exporter
    ? new SimpleSpanProcessor(options.exporter)
    : new BatchSpanProcessor(new OTLPTraceExporter({ url: collectorUrl }), { scheduledDelayMillis: 300 })
  const provider = new WebTracerProvider({
    resource: resourceFromAttributes({ 'service.name': options.serviceName }),
    spanProcessors: [processor],
  })
  const tracer = provider.getTracer('click-to-handler-web')
  const propagator = new W3CTraceContextPropagator()
  // Whatever fetch the page has now (possibly the app's own wrapper) is what click-to-handler calls.
  const original: Fetch = window.fetch
  const exporter = exporterFetch(original)
  // Same for XMLHttpRequest: wrap whatever the page already installed.
  const originalOpen = XMLHttpRequest.prototype.open
  const originalSetRequestHeader = XMLHttpRequest.prototype.setRequestHeader
  const originalSend = XMLHttpRequest.prototype.send
  type XhrMeta = { method: string; url: string; hasTraceparent: boolean; sent: boolean; finish?: (status: number, error?: unknown) => void }
  const xhrMeta = new WeakMap<XMLHttpRequest, XhrMeta>()

  /** Undefined for what is no URL. Such a request goes out untouched, so that it fails with the browser's own error. */
  const resolve = (input: RequestInfo | URL): URL | undefined => {
    try { return new URL(input instanceof Request ? input.url : String(input), location.href) } catch { return undefined }
  }
  /**
   * "join": the request gets a traceparent header, so the server's steps join it. "record": it goes to another origin on
   * this computer and is recorded, but sent exactly as the app made it: a new header could make its CORS check fail.
   */
  const modeOf = (url: URL | undefined): 'join' | 'record' | undefined => {
    if (!url || url.href === collectorUrl) return undefined
    // Not p.test(): with the flag g or y it goes on where the last match ended.
    if (url.origin === location.origin || propagateTo.some(p => (typeof p === 'string' ? url.href.startsWith(p) : url.href.search(p) >= 0))) return 'join'
    return onThisComputer(url) && !isTelemetry(url) ? 'record' : undefined
  }

  const windowMs = options.windowMs ?? 1000
  const textLabels = options.textLabels ?? true

  // A click is turned into a span only if a request follows it, and dropped if the click starts an explicit interaction.
  type Pending = { label: string; source: string; event: string; at: number; wallMs: number; span?: Span }
  let pending: Pending | null = null

  function onInteraction(event: Event, kind: 'click' | 'submit') {
    const target = event.target instanceof Element ? event.target : null
    const element = kind === 'submit' ? target : target?.closest('[data-click-to-handler],button,a,summary,input[type=submit],input[type=button],input[type=checkbox],input[type=radio],[role=button],[role=menuitem],[role=menuitemcheckbox],[role=menuitemradio],[role=tab],[role=option],[role=switch],[role=checkbox],[role=radio],[role=link]')
    if (!element) return
    const submitter = kind === 'submit' ? (event as SubmitEvent).submitter : null
    const { label, source } = submitter ? labelOf(submitter, 'click', textLabels) : labelOf(element, kind, textLabels)
    pending = { label, source, event: kind, at: performance.now(), wallMs: Date.now() }
  }

  function heuristicSpan(p: Pending): Span {
    if (!p.span) {
      p.span = tracer.startSpan(`interaction: ${p.label}`, {
        startTime: p.wallMs,
        attributes: {
          'click_to_handler.interaction.name': p.label,
          'click_to_handler.interaction.label_source': p.source,
          'click_to_handler.interaction.event': p.event,
          'click_to_handler.correlation': 'heuristic',
        },
      }, ROOT_CONTEXT)
      p.span.end(p.wallMs)
    }
    return p.span
  }

  const recentPending = () => (pending && performance.now() - pending.at <= windowMs ? pending : null)

  function heuristicFetch(input: RequestInfo | URL, init?: RequestInit): Promise<Response> {
    const recent = recentPending()
    if (!recent) return original(input, init)
    let parent: Span | undefined
    try {
      const request = input instanceof Request ? input : undefined
      // Checked here too, so an untraceable request (collector, a site elsewhere) never creates the interaction span.
      if (!headersCarryTrace(init?.headers ?? request?.headers) && modeOf(resolve(input))) parent = heuristicSpan(recent)
    } catch {
      // Arguments that cannot be read: fetch refuses them too, with a rejected promise.
    }
    return parent ? tracedFetch(parent, 'heuristic', input, init) : original(input, init)
  }

  const onClick = (event: Event) => onInteraction(event, 'click')
  const onSubmit = (event: Event) => onInteraction(event, 'submit')

  function traceHeaders(span: Span): Record<string, string> {
    const carrier: Record<string, string> = {}
    propagator.inject(trace.setSpan(ROOT_CONTEXT, span), carrier, { set: (c, key, value) => { c[key] = value } })
    return carrier
  }

  function startClient(parent: Span, correlation: string, method: string, url: URL): Span {
    // Only a request that the server cannot join says where it went.
    const origin = modeOf(url) === 'record' ? url.origin : undefined
    return tracer.startSpan(`${method} ${origin ?? ''}${url.pathname}`, {
      kind: SpanKind.CLIENT,
      // Path only: query strings and fragments may hold sensitive values.
      attributes: {
        'http.request.method': method,
        'url.path': url.pathname,
        'click_to_handler.correlation': correlation,
        ...(origin && { 'click_to_handler.request.origin': origin }),
      },
    }, trace.setSpan(ROOT_CONTEXT, parent))
  }

  function endClient(span: Span | undefined, status: number, error?: unknown) {
    if (!span) return
    if (status) span.setAttribute('http.response.status_code', status)
    if (error || status >= 500) span.setStatus({ code: SpanStatusCode.ERROR, message: error ? String(error) : `HTTP ${status}` })
    span.end()
  }

  async function tracedFetch(parent: Span, correlation: string, input: RequestInfo | URL, init?: RequestInit): Promise<Response> {
    const url = resolve(input)
    const mode = modeOf(url)
    if (!url || !mode) return original(input, init)
    const request = input instanceof Request ? input : undefined
    const method = (init?.method ?? request?.method ?? 'GET').toUpperCase()
    const span = startClient(parent, correlation, method, url)
    try {
      const response = mode === 'record'
        ? await original(input, init)
        : await original(input, { ...init, headers: withTraceHeaders(init?.headers, request, traceHeaders(span)) })
      endClient(span, response.status)
      return response
    } catch (error) {
      endClient(span, 0, error)
      throw error
    }
  }

  const runtime: Runtime = {
    startInteraction(name) {
      pending = null
      const span = tracer.startSpan(`interaction: ${name}`, {
        attributes: { 'click_to_handler.interaction.name': name, 'click_to_handler.correlation': 'explicit' },
      }, ROOT_CONTEXT)
      return { name, span } satisfies Handle
    },
    endInteraction(handle, error) {
      const span = (handle as Handle).span
      if (error !== undefined) span.setStatus({ code: SpanStatusCode.ERROR, message: String(error) })
      span.end()
    },
    fetch: (handle, input, init) => tracedFetch((handle as Handle).span, 'explicit', input, init),
    beforeAxiosRequest(config) {
      const handle = config.clickToHandler as Handle | undefined
      const recent = handle ? null : recentPending()
      if (!handle && !recent) return config
      const url = resolve(axiosUrl(config))
      const mode = modeOf(url)
      if (!url || !mode || (!handle && axiosCarriesTrace(config.headers))) return config
      // Axios sends through XMLHttpRequest or fetch: without a header to recognise, the request would be recorded there again.
      if (mode === 'record' && !handle) return config
      const parent = handle ? handle.span : heuristicSpan(recent!)
      const span = startClient(parent, handle ? 'explicit' : 'heuristic', (config.method ?? 'get').toUpperCase(), url)
      ;(config as AxiosLikeConfig & { [axiosSpan]?: Span })[axiosSpan] = span
      if (mode === 'record') return config
      const carrier = traceHeaders(span)
      const headers = config.headers as { set?: (key: string, value: string) => void } | Record<string, string> | undefined
      if (headers && typeof (headers as { set?: unknown }).set === 'function')
        for (const [key, value] of Object.entries(carrier)) (headers as { set: (k: string, v: string) => void }).set(key, value)
      else config.headers = { ...(headers as Record<string, string> | undefined), ...carrier }
      return config
    },
    afterAxiosResponse(config, status, error) {
      // Axios rejects every non-2xx; like fetch, only network errors and 5xx count as span errors.
      endClient((config as (AxiosLikeConfig & { [axiosSpan]?: Span }) | undefined)?.[axiosSpan], status, status ? undefined : error)
    },
  }

  // The patch keeps OpenTelemetry's `__original` convention so the OTLP exporter bypasses it.
  const patched = Object.assign(((input: RequestInfo | URL, init?: RequestInit) => heuristicFetch(input, init)) as Fetch, { __original: exporter.fetch })

  const patchedOpen = function (this: XMLHttpRequest, ...args: unknown[]) {
    const previous = xhrMeta.get(this)
    const result = (originalOpen as (...openArgs: unknown[]) => void).apply(this, args)
    try {
      previous?.finish?.(0, 'abort')
      xhrMeta.set(this, {
        method: String(args[0] ?? 'GET').toUpperCase(),
        url: String(args[1] ?? ''),
        hasTraceparent: false,
        sent: false,
      })
    } catch {
      // Reading the URL after a successful open must never throw.
    }
    return result
  } as typeof originalOpen

  const patchedSetRequestHeader = function (this: XMLHttpRequest, name: string, value: string) {
    const result = originalSetRequestHeader.call(this, name, value)
    try {
      const meta = xhrMeta.get(this)
      if (meta && String(name).toLowerCase() === 'traceparent') meta.hasTraceparent = true
    } catch {
      // Header bookkeeping must not change setRequestHeader's own result.
    }
    return result
  }

  const patchedSend = function (this: XMLHttpRequest, ...args: unknown[]) {
    const recent = recentPending()
    const meta = xhrMeta.get(this)
    const pass = () => (originalSend as (...sendArgs: unknown[]) => void).apply(this, args)
    if (meta?.sent) return pass()
    if (meta) meta.sent = true
    if (!recent || !meta) return pass()
    const url = resolve(meta.url)
    const mode = modeOf(url)
    if (meta.hasTraceparent || !url || !mode) return pass()
    const span = startClient(heuristicSpan(recent), 'heuristic', meta.method, url)
    const carrier = mode === 'join' ? traceHeaders(span) : {}
    const listeners = new AbortController()
    let ended = false
    const finish = (status: number, error?: unknown) => {
      if (ended) return
      ended = true
      listeners.abort()
      if (meta.finish === finish) meta.finish = undefined
      endClient(span, status, error)
    }
    meta.finish = finish
    this.addEventListener('load', () => finish(this.status), { signal: listeners.signal })
    this.addEventListener('error', () => finish(0, 'error'), { signal: listeners.signal })
    this.addEventListener('timeout', () => finish(0, 'timeout'), { signal: listeners.signal })
    this.addEventListener('abort', () => finish(0, 'abort'), { signal: listeners.signal })
    try {
      for (const [key, value] of Object.entries(carrier)) originalSetRequestHeader.call(this, key, value)
      return pass()
    } catch (error) {
      finish(0, error)
      throw error
    }
  } as typeof originalSend

  document.addEventListener('click', onClick, { capture: true, passive: true })
  document.addEventListener('submit', onSubmit, { capture: true, passive: true })
  window.fetch = patched
  XMLHttpRequest.prototype.open = patchedOpen
  XMLHttpRequest.prototype.setRequestHeader = patchedSetRequestHeader
  XMLHttpRequest.prototype.send = patchedSend
  setRuntime(runtime)

  const handle: ClickToHandlerHandle = {
    collectorUrl,
    async shutdown() {
      document.removeEventListener('click', onClick, { capture: true })
      document.removeEventListener('submit', onSubmit, { capture: true })
      if (window.fetch === patched) window.fetch = original
      if (XMLHttpRequest.prototype.open === patchedOpen) XMLHttpRequest.prototype.open = originalOpen
      if (XMLHttpRequest.prototype.setRequestHeader === patchedSetRequestHeader) XMLHttpRequest.prototype.setRequestHeader = originalSetRequestHeader
      if (XMLHttpRequest.prototype.send === patchedSend) XMLHttpRequest.prototype.send = originalSend
      exporter.frame?.remove()
      setRuntime(undefined)
      active = undefined
      await provider.shutdown()
    },
  }
  active = handle
  return handle
}

/** A loopback name, or the page's own host name with another port or scheme. */
function onThisComputer(url: URL): boolean {
  if (url.protocol !== 'http:' && url.protocol !== 'https:') return false
  const host = url.hostname
  return host === 'localhost' || host.endsWith('.localhost') || host === '127.0.0.1' || host === '[::1]' || host === location.hostname
}

/** The app's own OpenTelemetry export to a local collector is not something a click asked for. */
const isTelemetry = (url: URL) => /\/v1\/(traces|metrics|logs)$/.test(url.pathname)

/**
 * The OTLP exporter sends through `fetch.__original`. When the app has wrapped fetch (auth headers, error toasts),
 * exports must not go through that wrapper, so they use a native fetch from a hidden frame.
 */
function exporterFetch(current: Fetch): { fetch: Fetch; frame?: HTMLIFrameElement } {
  if (/\[native code\]/.test(Function.prototype.toString.call(current))) return { fetch: current }
  const frame = document.createElement('iframe')
  frame.style.display = 'none'
  frame.setAttribute('aria-hidden', 'true')
  frame.tabIndex = -1
  document.documentElement.appendChild(frame)
  const native = (frame.contentWindow as (Window & { fetch?: Fetch }) | null)?.fetch
  if (typeof native === 'function') return { fetch: (input, init) => native(input, init), frame }
  frame.remove()
  return { fetch: current }
}

/** Adds trace headers in the form the caller used, so an app's own fetch wrapper (often `{ ...init.headers }`) still sees every header. */
function withTraceHeaders(headers: HeadersInit | undefined, request: Request | undefined, carrier: Record<string, string>): HeadersInit {
  if (headers === undefined && !request) return carrier
  if (headers === undefined || headers instanceof Headers) {
    const copy = new Headers(headers ?? request!.headers)
    for (const [key, value] of Object.entries(carrier)) copy.set(key, value)
    return copy
  }
  if (yieldsPairs(headers)) return [...headers, ...Object.entries(carrier)]
  return { ...headers, ...carrier }
}

/** An array, but also a Map or the Headers of another window: fetch takes them all. */
function yieldsPairs(headers: HeadersInit): headers is [string, string][] {
  return Symbol.iterator in headers
}

/** The URL Axios will request: it joins baseURL and url as strings (combineURLs), not as WHATWG URL resolution. */
function axiosUrl(config: AxiosLikeConfig): string {
  const url = config.url ?? ''
  const absolute = /^([a-z][a-z\d+\-.]*:)?\/\//i.test(url)
  return config.baseURL && (!absolute || config.allowAbsoluteUrls === false)
    ? (url ? `${config.baseURL.replace(/\/?\/$/, '')}/${url.replace(/^\/+/, '')}` : config.baseURL)
    : url
}

function headersCarryTrace(headers: HeadersInit | undefined): boolean {
  if (!headers) return false
  if (headers instanceof Headers) return headers.has('traceparent')
  // A generator can be read only once, and that belongs to fetch: leave such a request alone.
  if (yieldsPairs(headers) && (headers[Symbol.iterator]() as unknown) === headers) return true
  const names = yieldsPairs(headers) ? Array.from(headers, pair => pair[0]) : Object.keys(headers)
  return names.some(name => String(name).toLowerCase() === 'traceparent')
}

function axiosCarriesTrace(headers: unknown): boolean {
  if (!headers || typeof headers !== 'object') return false
  const has = (headers as { has?: unknown }).has
  if (typeof has === 'function') return Boolean(has.call(headers, 'traceparent'))
  return Object.keys(headers).some(key => key.toLowerCase() === 'traceparent')
}

export type { AxiosLikeConfig }
