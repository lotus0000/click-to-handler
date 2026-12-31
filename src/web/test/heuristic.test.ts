import { afterEach, describe, expect, it, vi } from 'vitest'
import { trackInteraction } from '../src/index'
import { named, parentId, sleep, start, traceparent } from './support'

function button(html: string): HTMLElement {
  document.body.innerHTML = html
  return document.body.querySelector('button, a, [role=button], input')!
}

describe('heuristic correlation', () => {
  let current: ReturnType<typeof start> | undefined
  afterEach(async () => {
    await current?.stop()
    current = undefined
    document.body.innerHTML = ''
  })

  it('links a plain fetch after a click and marks it heuristic', async () => {
    current = start()
    button('<button data-click-to-handler="Quick order">Order</button>').click()

    await fetch('/api/orders', { method: 'POST' })

    const [interaction] = named(current.spans(), 'interaction: Quick order')
    const [client] = named(current.spans(), 'POST /api/orders')
    expect(interaction.attributes['click_to_handler.correlation']).toBe('heuristic')
    expect(interaction.attributes['click_to_handler.interaction.label_source']).toBe('data-click-to-handler')
    expect(interaction.attributes['click_to_handler.interaction.event']).toBe('click')
    expect(parentId(client)).toBe(interaction.spanContext().spanId)
    expect(client.attributes['click_to_handler.correlation']).toBe('heuristic')
    expect(traceparent(current.calls[0])).toContain(interaction.spanContext().traceId)
  })

  it('does nothing for requests after the window', async () => {
    current = start({ windowMs: 30 })
    button('<button>Order</button>').click()
    await sleep(60)

    await fetch('/api/orders')

    expect(current.spans()).toHaveLength(0)
    expect(traceparent(current.calls[0])).toBeNull()
  })

  it('a click without a request creates no span', async () => {
    current = start({ windowMs: 30 })
    button('<button>Order</button>').click()
    await sleep(60)

    expect(current.spans()).toHaveLength(0)
  })

  it('an explicit interaction in the same click cancels the heuristic one', async () => {
    current = start()
    const b = button('<button>Order</button>')
    let done: Promise<unknown> = Promise.resolve()
    b.addEventListener('click', () => {
      done = Promise.all([trackInteraction('Explicit order', ix => ix.fetch('/api/orders')), fetch('/api/side-refresh')])
    })

    b.click()
    await done

    expect(current.spans().filter(s => s.name.startsWith('interaction: ')).map(s => s.name)).toEqual(['interaction: Explicit order'])
  })

  it('requests that already carry a traceparent are left alone', async () => {
    current = start()
    const existing = '00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01'
    button('<button>Order</button>').click()

    await fetch('/api/orders', { headers: { traceparent: existing } })

    expect(traceparent(current.calls[0])).toBe(existing)
    expect(current.spans()).toHaveLength(0)
  })

  it('cross-origin requests get no header unless allow-listed', async () => {
    current = start({ propagateTo: [/^https:\/\/api\.example\//] })
    button('<button>Order</button>').click()

    await fetch('https://thirdparty.example/x')
    await fetch('https://api.example/v1/orders')

    expect(traceparent(current.calls[0])).toBeNull()
    expect(traceparent(current.calls[1])).not.toBeNull()
    expect(named(current.spans(), 'GET /x')).toHaveLength(0)
  })

  it('a request to another origin on this computer is recorded and sent exactly as the app made it', async () => {
    current = start()
    const init = { method: 'POST', headers: { 'x-app': '1' } }
    const origins = ['https://localhost:7042', 'http://api.localhost:5000', 'http://127.0.0.1:5001', 'http://[::1]:5002']
    for (const origin of origins) {
      button('<button>Order</button>').click()
      await fetch(`${origin}/api/orders?secret=1`, init)

      const [client] = named(current.spans(), `POST ${origin}/api/orders`)
      expect(client.attributes['click_to_handler.request.origin']).toBe(origin)
      expect(client.attributes['url.path']).toBe('/api/orders')
      expect(parentId(client)).toBe(named(current.spans(), 'interaction: Order').at(-1)!.spanContext().spanId)
    }
    expect(vi.mocked(current.fake).mock.calls.map(c => c[1])).toEqual(origins.map(() => init))
    for (const [, sent] of vi.mocked(current.fake).mock.calls) expect(sent).toBe(init)
    expect(JSON.stringify(current.spans().map(s => s.attributes))).not.toContain('secret')
  })

  it('without a click, or for telemetry, a request to another origin on this computer is not recorded', async () => {
    current = start()
    await fetch('https://localhost:7042/api/orders')
    button('<button>Order</button>').click()
    await fetch('http://localhost:4999/v1/logs', { method: 'POST' })
    await fetch('https://localhost.example/api/orders')

    expect(current.spans()).toHaveLength(0)
  })

  it('with propagateTo, a request to another origin on this computer is joined as before', async () => {
    current = start({ propagateTo: ['https://localhost:7042'] })
    button('<button>Order</button>').click()

    await fetch('https://localhost:7042/api/orders')

    const [client] = named(current.spans(), 'GET /api/orders')
    expect(client.attributes['click_to_handler.request.origin']).toBeUndefined()
    expect(traceparent(current.calls[0])).toContain(client.spanContext().spanId)
  })

  it.each([/^http:\/\/localhost:5001/g, /http:\/\/localhost:5001/y])('a propagateTo pattern with the flags of %s matches every request', async pattern => {
    current = start({ propagateTo: [pattern] })
    for (const path of ['/api/a', '/api/b', '/api/c']) {
      button('<button>Order</button>').click()
      await fetch(`http://localhost:5001${path}`)
    }

    expect(current.calls.map(call => traceparent(call) !== null)).toEqual([true, true, true])
    expect(current.spans().filter(s => s.attributes['click_to_handler.request.origin'])).toHaveLength(0)
  })

  it('what fetch refuses is refused in the same way after a click: as a rejected promise', async () => {
    current = start()
    button('<button>Order</button>').click()

    const refused = [
      fetch('http://[invalid'),
      fetch('/api/orders', { headers: [[]] as unknown as HeadersInit }),
      fetch('/api/orders', { headers: [[Object.create(null), '1']] as unknown as HeadersInit }),
    ]

    for (const answer of refused) await expect(answer).rejects.toBeInstanceOf(TypeError)
    expect(current.fake).toHaveBeenCalledTimes(3)
  })

  // fetch takes headers from everything that yields pairs, also from the Headers of another window or a polyfill.
  it.each([
    ['a Map', () => new Map([['x-app', '1']])],
    ['an object that yields pairs', () => ({ *[Symbol.iterator]() { yield ['x-app', '1'] } })],
    ['a generator, which can be read once', () => (function* () { yield ['x-app', '1'] })()],
  ])('headers in %s arrive', async (_, headers) => {
    current = start()
    button('<button>Order</button>').click()

    await fetch('/api/orders', { headers: headers() as unknown as HeadersInit })

    expect(current.calls[0].headers.get('x-app')).toBe('1')
  })

  it('a traceparent in a Map is recognised', async () => {
    current = start()
    button('<button>Order</button>').click()
    const existing = '00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01'

    await fetch('/api/orders', { headers: new Map([['Traceparent', existing]]) as unknown as HeadersInit })

    expect(traceparent(current.calls[0])).toBe(existing)
    expect(current.spans()).toHaveLength(0)
  })

  it('requests to the collector are never traced, and the original fetch is exposed', async () => {
    current = start()
    button('<button>Order</button>').click()

    await fetch('http://localhost:4318/v1/traces', { method: 'POST' })

    expect(traceparent(current.calls[0])).toBeNull()
    expect(current.spans()).toHaveLength(0)
    expect((window.fetch as typeof fetch & { __original?: unknown }).__original).toBe(current.fake)
  })

  it('Clicks_on_nested_elements_use_the_enclosing_button', async () => {
    current = start()
    document.body.innerHTML = '<button aria-label="Delete order"><svg><path id="icon"></path></svg></button>'
    document.getElementById('icon')!.dispatchEvent(new MouseEvent('click', { bubbles: true }))

    await fetch('/api/orders/1', { method: 'DELETE' })

    const [interaction] = named(current.spans(), 'interaction: Delete order')
    expect(interaction.attributes['click_to_handler.interaction.label_source']).toBe('aria-label')
  })

  it('labels come from markup in priority order', async () => {
    current = start()
    const cases: Array<[string, string, string]> = [
      ['<button aria-label="Close dialog">×</button>', 'Close dialog', 'aria-label'],
      ['<button>  Save\n   changes  </button>', 'Save changes', 'text'],
      ['<a href="#" role="button">Open report</a>', 'Open report', 'text'],
      ['<input type="submit" value="Send">', 'Send', 'text'],
      [`<button>${'x'.repeat(60)}</button>`, 'x'.repeat(40), 'text'],
    ]
    for (const [html, label, source] of cases) {
      button(html).dispatchEvent(new MouseEvent('click', { bubbles: true }))
      await fetch('/api/x')
      const [interaction] = named(current.spans(), `interaction: ${label}`)
      expect(interaction.attributes['click_to_handler.interaction.label_source']).toBe(source)
    }
  })

  it('clicks on summary, checkbox, radio and ARIA roles start a heuristic interaction', async () => {
    current = start()
    const cases: Array<[string, string]> = [
      ['<details><summary>More filters</summary></details>', 'summary'],
      ['<input type="checkbox" aria-label="Remember me">', 'input[type=checkbox]'],
      ['<input type="radio" aria-label="Pay by card">', 'input[type=radio]'],
      ['<div role="menuitem">Rename</div>', '[role=menuitem]'],
      ['<div role="menuitemcheckbox">Show totals</div>', '[role=menuitemcheckbox]'],
      ['<div role="menuitemradio">Sort by name</div>', '[role=menuitemradio]'],
      ['<div role="tab">Overview</div>', '[role=tab]'],
      ['<div role="option">KB-01</div>', '[role=option]'],
      ['<div role="switch">Dark mode</div>', '[role=switch]'],
      ['<div role="checkbox">Select all</div>', '[role=checkbox]'],
      ['<div role="radio">Express</div>', '[role=radio]'],
      ['<div role="link">Docs</div>', '[role=link]'],
    ]
    for (const [html, selector] of cases) {
      document.body.innerHTML = html
      document.querySelector(selector)!.dispatchEvent(new MouseEvent('click', { bubbles: true }))
      await fetch('/api/x')
    }
    expect(current.spans().filter(s => s.name.startsWith('interaction: ')).map(s => s.name)).toEqual([
      'interaction: More filters',
      'interaction: Remember me',
      'interaction: Pay by card',
      'interaction: Rename',
      'interaction: Show totals',
      'interaction: Sort by name',
      'interaction: Overview',
      'interaction: KB-01',
      'interaction: Dark mode',
      'interaction: Select all',
      'interaction: Express',
      'interaction: Docs',
    ])
  })

  it('a checkbox or radio is labelled from its label element, never from a typed value', async () => {
    current = start()
    document.body.innerHTML = `
      <input id="email" value="typed-secret">
      <label for="remember">Stay signed in</label>
      <input id="remember" type="checkbox" value="checkbox-secret">
      <label>Pay by card <input type="radio" name="pay" value="radio-secret"></label>`

    document.getElementById('remember')!.dispatchEvent(new MouseEvent('click', { bubbles: true }))
    await fetch('/api/session')
    document.querySelector('input[type=radio]')!.dispatchEvent(new MouseEvent('click', { bubbles: true }))
    await fetch('/api/pay')

    const labels = current.spans().filter(s => s.name.startsWith('interaction: ')).map(s => s.name)
    expect(labels).toEqual(['interaction: Stay signed in', 'interaction: Pay by card'])
    const text = JSON.stringify(current.spans().map(s => ({ name: s.name, attributes: s.attributes })))
    for (const secret of ['typed-secret', 'checkbox-secret', 'radio-secret'])
      expect(text).not.toContain(secret)
  })

  it('a click on empty space starts nothing', async () => {
    current = start()
    document.body.innerHTML = '<div id="empty">plain text</div>'
    document.getElementById('empty')!.dispatchEvent(new MouseEvent('click', { bubbles: true }))

    await fetch('/api/x')

    expect(current.spans()).toHaveLength(0)
  })

  it('textLabels: false falls back to the tag name', async () => {
    current = start({ textLabels: false })
    button('<button>Secret customer name</button>').click()

    await fetch('/api/x')

    expect(named(current.spans(), 'interaction: button')).toHaveLength(1)
  })

  it('textLabels: false does not record checkbox label text', async () => {
    current = start({ textLabels: false })
    document.body.innerHTML = '<label>Jane Example <input type="checkbox"></label>'
    document.querySelector('input')!.dispatchEvent(new MouseEvent('click', { bubbles: true }))

    await fetch('/api/x')

    expect(named(current.spans(), 'interaction: input')).toHaveLength(1)
    expect(JSON.stringify(current.spans().map(s => ({ name: s.name, attributes: s.attributes })))).not.toContain('Jane Example')
  })

  it('form submits use the submitter text, or the form name without one', async () => {
    current = start()
    document.body.innerHTML = '<form name="login"><input name="email"><button type="submit">Sign in</button></form>'
    const form = document.querySelector('form')!
    form.addEventListener('submit', e => e.preventDefault())

    form.requestSubmit(document.querySelector('button')!)
    await fetch('/api/login', { method: 'POST' })
    await sleep(0)
    form.requestSubmit()
    await fetch('/api/login', { method: 'POST' })

    const sources = current.spans().filter(s => s.name.startsWith('interaction: ')).map(s => [s.name, s.attributes['click_to_handler.interaction.event']])
    expect(sources).toEqual([['interaction: Sign in', 'submit'], ['interaction: form login', 'submit']])
  })
})
