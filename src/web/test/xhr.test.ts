import { SpanStatusCode } from '@opentelemetry/api'
import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import { installFakeXhr, named, parentId, sendXhr, sleep, start } from './support'

function button(html = '<button>Order</button>'): HTMLElement {
  document.body.innerHTML = html
  return document.body.querySelector('button')!
}

describe('XMLHttpRequest heuristic correlation', () => {
  let current: ReturnType<typeof start> | undefined
  let xhr: ReturnType<typeof installFakeXhr> | undefined

  beforeEach(() => { xhr = installFakeXhr() })
  afterEach(async () => {
    await current?.stop()
    current = undefined
    xhr?.restore()
    xhr = undefined
    document.body.innerHTML = ''
  })

  it('links a plain XMLHttpRequest after a click and marks it heuristic', async () => {
    current = start()
    button('<button data-click-to-handler="Quick order">Order</button>').click()

    await sendXhr('POST', '/api/orders')

    const [interaction] = named(current.spans(), 'interaction: Quick order')
    const [client] = named(current.spans(), 'POST /api/orders')
    expect(interaction.attributes['click_to_handler.correlation']).toBe('heuristic')
    expect(parentId(client)).toBe(interaction.spanContext().spanId)
    expect(client.attributes['click_to_handler.correlation']).toBe('heuristic')
    expect(xhr!.calls[0].headers.get('traceparent')).toContain(interaction.spanContext().traceId)
  })

  it('does nothing for requests after the window', async () => {
    current = start({ windowMs: 30 })
    button().click()
    await sleep(60)

    await sendXhr('GET', '/api/orders')

    expect(current.spans()).toHaveLength(0)
    expect(xhr!.calls[0].headers.get('traceparent')).toBeNull()
  })

  it('does nothing without a click', async () => {
    current = start()

    await sendXhr('GET', '/api/orders')

    expect(current.spans()).toHaveLength(0)
    expect(xhr!.calls[0].headers.get('traceparent')).toBeNull()
  })

  it('requests to the collector are never traced', async () => {
    current = start()
    button().click()

    await sendXhr('POST', 'http://localhost:4318/v1/traces')

    expect(xhr!.calls[0].headers.get('traceparent')).toBeNull()
    expect(current.spans()).toHaveLength(0)
  })

  it('cross-origin requests get no header unless allow-listed', async () => {
    current = start({ propagateTo: [/^https:\/\/api\.example\//] })
    button().click()

    await sendXhr('GET', 'https://thirdparty.example/x')
    await sendXhr('GET', 'https://api.example/v1/orders')

    expect(xhr!.calls[0].headers.get('traceparent')).toBeNull()
    expect(xhr!.calls[1].headers.get('traceparent')).not.toBeNull()
    expect(named(current.spans(), 'GET /x')).toHaveLength(0)
    expect(named(current.spans(), 'GET /v1/orders')).toHaveLength(1)
  })

  it('a request to another origin on this computer is recorded without a header', async () => {
    current = start()
    button().click()

    await sendXhr('GET', 'https://localhost:7042/api/orders')

    const [client] = named(current.spans(), 'GET https://localhost:7042/api/orders')
    expect(client.attributes['click_to_handler.request.origin']).toBe('https://localhost:7042')
    expect(client.attributes['http.response.status_code']).toBe(200)
    expect([...xhr!.calls[0].headers.keys()]).toEqual([])
  })

  it('requests that already carry a traceparent are left alone', async () => {
    current = start()
    const existing = '00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01'
    button().click()

    await sendXhr('GET', '/api/orders', { TraceParent: existing })

    expect(xhr!.calls[0].headers.get('traceparent')).toBe(existing)
    expect(current.spans()).toHaveLength(0)
  })

  it('ends the span on a network error, timeout, abort, 500 and 404', async () => {
    current = start()

    button().click()
    await sendXhr('GET', '/api/network-down')
    button().click()
    await sendXhr('GET', '/api/timeout')
    button().click()
    const aborted = new XMLHttpRequest()
    aborted.open('GET', '/api/slow')
    const abortDone = new Promise<void>(resolve => aborted.addEventListener('abort', () => resolve()))
    aborted.send()
    aborted.abort()
    await abortDone
    button().click()
    await sendXhr('GET', '/api/boom')
    button().click()
    await sendXhr('GET', '/api/missing')

    const down = named(current.spans(), 'GET /api/network-down')[0]
    const timeout = named(current.spans(), 'GET /api/timeout')[0]
    const abort = named(current.spans(), 'GET /api/slow')[0]
    const boom = named(current.spans(), 'GET /api/boom')[0]
    const missing = named(current.spans(), 'GET /api/missing')[0]
    expect(down.status.code).toBe(SpanStatusCode.ERROR)
    expect(down.status.message).toBe('error')
    expect(timeout.status.code).toBe(SpanStatusCode.ERROR)
    expect(timeout.status.message).toBe('timeout')
    expect(abort.status.code).toBe(SpanStatusCode.ERROR)
    expect(abort.status.message).toBe('abort')
    expect(boom.attributes['http.response.status_code']).toBe(500)
    expect(boom.status.code).toBe(SpanStatusCode.ERROR)
    expect(missing.attributes['http.response.status_code']).toBe(404)
    expect(missing.status.code).toBe(SpanStatusCode.UNSET)
  })

  it('open called twice uses the second URL', async () => {
    current = start()
    button().click()
    const xhrObj = new XMLHttpRequest()
    xhrObj.open('GET', '/api/first')
    xhrObj.open('POST', '/api/second')
    const done = new Promise<void>(resolve => xhrObj.addEventListener('load', () => resolve()))
    xhrObj.send()
    await done

    expect(named(current.spans(), 'GET /api/first')).toHaveLength(0)
    expect(named(current.spans(), 'POST /api/second')).toHaveLength(1)
    expect(xhr!.calls[0].url).toBe('/api/second')
  })

  it('a bad URL gives the browser\'s own error', () => {
    current = start()
    const xhrObj = new XMLHttpRequest()
    const native = new XMLHttpRequest()
    let nativeError: unknown
    try { native.open('GET', 'http://[') } catch (error) { nativeError = error }

    expect(() => xhrObj.open('GET', 'http://[')).toThrow()
    try { xhrObj.open('GET', 'http://[') } catch (error) {
      expect((error as Error).name).toBe((nativeError as Error).name)
      expect((error as Error).message).toBe((nativeError as Error).message)
    }
  })

  it('two-argument open stays asynchronous', async () => {
    current = start()
    button().click()
    const xhrObj = new XMLHttpRequest()
    xhrObj.open('GET', '/api/orders')
    expect(xhr!.calls).toHaveLength(0)
    const pending = new Promise<void>(resolve => xhrObj.addEventListener('load', () => resolve()))
    let returned = false
    xhrObj.send()
    returned = true
    expect(returned).toBe(true)
    expect(xhr!.calls[0].openArgCount).toBe(2)
    await pending
    expect(named(current.spans(), 'GET /api/orders')).toHaveLength(1)
  })

  it('passes optional open arguments on exactly as given', () => {
    current = start()
    const probe = new XMLHttpRequest() as XMLHttpRequest & { __xhr?: { openArgs: unknown[]; openArgCount: number } }
    probe.open('GET', '/api/orders', true, 'user', 'secret')

    expect(probe.__xhr?.openArgCount).toBe(5)
    expect(probe.__xhr?.openArgs).toEqual(['GET', '/api/orders', true, 'user', 'secret'])
  })

  it('a second send() throws the browser send error and leaves one finished span', async () => {
    current = start()
    button().click()
    const xhrObj = new XMLHttpRequest()
    xhrObj.open('GET', '/api/orders')
    const done = new Promise<void>(resolve => xhrObj.addEventListener('load', () => resolve()))
    xhrObj.send()

    expect(() => xhrObj.send()).toThrow(/Failed to execute 'send'/)
    await done

    const spans = named(current.spans(), 'GET /api/orders')
    expect(spans).toHaveLength(1)
    expect(spans[0].ended).toBe(true)
    expect(spans[0].attributes['http.response.status_code']).toBe(200)
  })

  it('open() during a running request ends the first span as abort', async () => {
    current = start()
    button().click()
    const xhrObj = new XMLHttpRequest()
    xhrObj.open('GET', '/api/first')
    xhrObj.send()
    xhrObj.open('GET', '/api/second')
    const done = new Promise<void>(resolve => xhrObj.addEventListener('load', () => resolve()))
    xhrObj.send()
    await done

    const first = named(current.spans(), 'GET /api/first')
    const second = named(current.spans(), 'GET /api/second')
    expect(first).toHaveLength(1)
    expect(second).toHaveLength(1)
    expect(first[0].ended).toBe(true)
    expect(first[0].status.code).toBe(SpanStatusCode.ERROR)
    expect(first[0].status.message).toBe('abort')
    expect(second[0].ended).toBe(true)
    expect(second[0].attributes['http.response.status_code']).toBe(200)
  })

  it('if the original send throws, the span ends and the error is rethrown', async () => {
    current = start()
    button().click()
    const xhrObj = new XMLHttpRequest()
    xhrObj.open('GET', '/api/send-throws')

    expect(() => xhrObj.send()).toThrow('send failed')
    expect(named(current.spans(), 'GET /api/send-throws')[0].status.code).toBe(SpanStatusCode.ERROR)
  })

  it('shutdown restores the original open, setRequestHeader and send', async () => {
    const open = XMLHttpRequest.prototype.open
    const setRequestHeader = XMLHttpRequest.prototype.setRequestHeader
    const send = XMLHttpRequest.prototype.send
    current = start()

    expect(XMLHttpRequest.prototype.open).not.toBe(open)
    expect(XMLHttpRequest.prototype.setRequestHeader).not.toBe(setRequestHeader)
    expect(XMLHttpRequest.prototype.send).not.toBe(send)

    await current.stop()
    current = undefined

    expect(XMLHttpRequest.prototype.open).toBe(open)
    expect(XMLHttpRequest.prototype.setRequestHeader).toBe(setRequestHeader)
    expect(XMLHttpRequest.prototype.send).toBe(send)
  })

  it('an app XMLHttpRequest wrapper installed earlier is still called', async () => {
    xhr!.restore()
    const seen: string[] = []
    const inner = XMLHttpRequest.prototype.open
    XMLHttpRequest.prototype.open = function (this: XMLHttpRequest, method: string, url: string | URL, ...rest: unknown[]) {
      seen.push('wrapped')
      return (inner as (...args: unknown[]) => void).apply(this, [method, url, ...rest])
    } as typeof XMLHttpRequest.prototype.open
    xhr = installFakeXhr()
    current = start()
    button().click()

    await sendXhr('GET', '/api/orders')

    expect(seen).toEqual(['wrapped'])
    expect(named(current.spans(), 'GET /api/orders')).toHaveLength(1)
  })
})
