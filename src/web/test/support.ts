import { InMemorySpanExporter, type ReadableSpan } from '@opentelemetry/sdk-trace-base'
import { vi } from 'vitest'
import { initClickToHandler, type ClickToHandlerOptions } from '../src/runtime'

export type Call = { url: string; method: string; headers: Headers; body: unknown }

/** Installs a fake network as window.fetch, then the runtime with an in-memory exporter. */
export function start(options: Partial<ClickToHandlerOptions> = {}) {
  const calls: Call[] = []
  const fake = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const request = input instanceof Request ? input : undefined
    const url = new URL(request ? request.url : String(input), location.href).href
    calls.push({
      url,
      method: (init?.method ?? request?.method ?? 'GET').toUpperCase(),
      headers: new Headers(init?.headers ?? request?.headers),
      body: init?.body ?? (request ? await request.clone().text() : undefined),
    })
    if (url.includes('/network-down')) throw new TypeError('Failed to fetch')
    return new Response('{}', { status: url.includes('/boom') ? 500 : 201 })
  })
  window.fetch = fake as typeof fetch
  const exporter = new InMemorySpanExporter()
  const handle = initClickToHandler({ collectorUrl: 'http://localhost:4318/v1/traces', serviceName: 'test-web', exporter, ...options })
  return {
    calls,
    fake,
    handle,
    spans: (): ReadableSpan[] => exporter.getFinishedSpans(),
    stop: () => handle.shutdown(),
  }
}

export const traceparent = (call: Call) => call.headers.get('traceparent')
export const sleep = (ms: number) => new Promise(resolve => setTimeout(resolve, ms))
export const named = (spans: ReadableSpan[], name: string) => spans.filter(s => s.name === name)
export const parentId = (span: ReadableSpan) => span.parentSpanContext?.spanId

export type XhrCall = { method: string; url: string; headers: Headers; openArgCount: number; openArgs: unknown[] }

type FakeXhr = XMLHttpRequest & {
  __xhr?: XhrCall
  __aborted?: boolean
  __inFlight?: boolean
  __token?: object
}

function invalidState(kind: 'send' | 'setRequestHeader') {
  return new DOMException(
    `Failed to execute '${kind}' on 'XMLHttpRequest': The object's state must be OPENED.`,
    'InvalidStateError',
  )
}

/**
 * Records XMLHttpRequest traffic and finishes each request without the network, so tests can
 * inspect headers the same way `start()` inspects fetch. Install before `start()`.
 */
export function installFakeXhr() {
  const calls: XhrCall[] = []
  const proto = XMLHttpRequest.prototype
  const nativeOpen = proto.open
  const nativeSet = proto.setRequestHeader
  const nativeSend = proto.send
  const nativeAbort = proto.abort

  proto.open = function (this: FakeXhr, method: string, url: string | URL, ...rest: unknown[]) {
    const result = (nativeOpen as (...args: unknown[]) => void).apply(this, [method, url, ...rest])
    // A second open() while a request is running cancels it and fires no abort event.
    this.__inFlight = false
    this.__token = {}
    this.__xhr = {
      method: String(method).toUpperCase(),
      url: String(url),
      headers: new Headers(),
      openArgCount: arguments.length,
      openArgs: [method, url, ...rest],
    }
    this.__aborted = false
    return result
  } as typeof proto.open

  proto.setRequestHeader = function (this: FakeXhr, name: string, value: string) {
    if (this.__inFlight) throw invalidState('setRequestHeader')
    nativeSet.call(this, name, value)
    this.__xhr?.headers.set(name, value)
  }

  proto.send = function (this: FakeXhr, _body?: Document | XMLHttpRequestBodyInit | null) {
    if (this.__inFlight) throw invalidState('send')
    const call = this.__xhr
    if (call) calls.push({ ...call, headers: new Headers(call.headers), openArgs: [...call.openArgs] })
    const url = call?.url ?? ''
    if (url.includes('/send-throws')) throw new Error('send failed')
    const xhr = this
    const token = this.__token
    this.__inFlight = true
    queueMicrotask(() => {
      if (xhr.__aborted || xhr.__token !== token) return
      const done = (type: 'load' | 'error' | 'timeout', status: number) => {
        xhr.__inFlight = false
        Object.defineProperty(xhr, 'status', { configurable: true, get: () => status })
        Object.defineProperty(xhr, 'statusText', { configurable: true, get: () => (status ? 'OK' : '') })
        Object.defineProperty(xhr, 'responseText', { configurable: true, get: () => '{}' })
        Object.defineProperty(xhr, 'response', { configurable: true, get: () => '{}' })
        Object.defineProperty(xhr, 'readyState', { configurable: true, get: () => 4 })
        Object.defineProperty(xhr, 'responseURL', { configurable: true, get: () => {
          try { return new URL(url, location.href).href } catch { return url }
        } })
        xhr.dispatchEvent(new ProgressEvent(type))
        xhr.dispatchEvent(new ProgressEvent('loadend'))
      }
      if (url.includes('/network-down')) return done('error', 0)
      if (url.includes('/timeout')) return done('timeout', 0)
      done('load', url.includes('/boom') ? 500 : url.includes('/missing') ? 404 : 200)
    })
  }

  proto.abort = function (this: FakeXhr) {
    this.__aborted = true
    this.__inFlight = false
    this.dispatchEvent(new ProgressEvent('abort'))
    this.dispatchEvent(new ProgressEvent('loadend'))
  }

  return {
    calls,
    restore() {
      proto.open = nativeOpen
      proto.setRequestHeader = nativeSet
      proto.send = nativeSend
      proto.abort = nativeAbort
    },
  }
}

export function sendXhr(method: string, url: string, headers?: Record<string, string>): Promise<XMLHttpRequest> {
  return new Promise(resolve => {
    const xhr = new XMLHttpRequest()
    xhr.open(method, url)
    if (headers) for (const [key, value] of Object.entries(headers)) xhr.setRequestHeader(key, value)
    xhr.addEventListener('load', () => resolve(xhr))
    xhr.addEventListener('error', () => resolve(xhr))
    xhr.addEventListener('timeout', () => resolve(xhr))
    xhr.addEventListener('abort', () => resolve(xhr))
    xhr.send()
  })
}
