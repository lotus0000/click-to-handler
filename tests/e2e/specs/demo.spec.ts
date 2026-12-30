import { readFileSync, rmSync } from 'node:fs'
import { expect, test, type BrowserContext, type Page } from '@playwright/test'
import { recorderFile, repo, urls } from '../env'

async function openBoth(context: BrowserContext) {
  const shop = await context.newPage()
  await shop.goto(urls.app)
  await expect(shop.getByRole('cell', { name: 'KB-01' })).toBeVisible()
  const viewer = await context.newPage()
  await viewer.goto(urls.viewer)
  await expect(viewer.getByRole('status', { name: 'Live connection' })).toHaveText(/Live/)
  return { shop, viewer }
}

const trace = (viewer: Page) => viewer.getByRole('main', { name: 'Trace' })
const rows = (viewer: Page) => viewer.getByRole('tree', { name: 'Execution tree' }).getByRole('treeitem')
const rowOf = (viewer: Page, kind: string) => rows(viewer).filter({ hasText: kind }).first()
const inspector = (viewer: Page) => viewer.getByRole('complementary', { name: 'Inspector' })

test('Create Order: click → tree → handler source → database span without SQL', async ({ context }) => {
  const { shop, viewer } = await openBoth(context)

  await shop.getByRole('button', { name: 'Create Order', exact: true }).click()
  await expect(shop.getByRole('status')).toHaveText('Order created (HTTP 201)')

  await expect(trace(viewer).getByText('Create order', { exact: true }).first()).toBeVisible()
  await expect(trace(viewer).getByText('linked by timing')).toHaveCount(0)
  await expect(trace(viewer).getByText('201', { exact: true })).toBeVisible()
  for (const kind of ['interaction', 'browser-request', 'server', 'endpoint', 'handler'])
    await expect(rows(viewer).filter({ hasText: kind }).first()).toBeVisible()
  await expect(rows(viewer).filter({ hasText: 'SELECT products' })).toHaveCount(1)
  await expect(rows(viewer).filter({ hasText: 'INSERT orders' })).toHaveCount(1)
  await expect(rows(viewer).filter({ hasText: 'route → OrderEndpoints.CreateOrder' })).toHaveCount(0)

  await rowOf(viewer, 'handler').click()
  await expect(inspector(viewer).getByRole('heading', { name: 'MinimalApiSample.Orders.OrderEndpoints.CreateOrder' })).toBeVisible()
  await expect(inspector(viewer).getByText(/MinimalApiSample\/Orders\/OrderEndpoints\.cs/)).toBeVisible()
  await expect(inspector(viewer).locator('.monaco-editor')).toContainText('CreateOrder')

  await rows(viewer).filter({ hasText: 'INSERT orders' }).click()
  await expect(inspector(viewer).getByText('SQL text, parameters and connection details are never exported.')).toBeVisible()
  await expect(inspector(viewer)).not.toContainText('VALUES')
})

test('the page-load request is a trace without an interaction', async ({ context }) => {
  const { viewer } = await openBoth(context)

  const list = viewer.getByRole('complementary', { name: 'Recent activity' })
  const pageLoad = list.getByRole('button').filter({ hasText: 'GET /api/products' }).first()
  await expect(pageLoad).toContainText('No interaction')
})

test('Out of stock: 500, the exception on the handler, and Explain names it', async ({ context }) => {
  const { shop, viewer } = await openBoth(context)

  await shop.getByRole('button', { name: 'Create Order (out of stock)' }).click()
  await expect(shop.getByRole('status')).toHaveText('Order failed (HTTP 500)')

  await expect(trace(viewer).getByText('Create order (out of stock)', { exact: true }).first()).toBeVisible()
  await expect(trace(viewer).getByText('500', { exact: true })).toBeVisible()
  const handler = rowOf(viewer, 'handler')
  await expect(handler).toContainText('error')
  await handler.click()
  const exception = inspector(viewer).getByRole('region', { name: 'Exception' })
  await expect(exception).toContainText('System.InvalidOperationException')
  await expect(exception).toContainText('Out of stock: MON-27')
  await expect(exception).toContainText('OrderService.CreateAsync')

  await viewer.getByRole('tab', { name: 'Explain' }).click()
  await expect(viewer.getByRole('region', { name: 'Errors' })).toContainText('Out of stock: MON-27')
})

test('a failed order shows the line that threw, and each line that led to it', async ({ context }) => {
  rmSync(recorderFile, { force: true })
  const { shop, viewer } = await openBoth(context)
  await shop.getByRole('button', { name: 'Create Order (out of stock)' }).click()
  await expect(trace(viewer).getByText('Create order (out of stock)', { exact: true }).first()).toBeVisible()

  const file = `${repo}/samples/MinimalApiSample/Orders/OrderService.cs`
  const line = readFileSync(file, 'utf8').split('\n').findIndex(l => l.includes('Out of stock')) + 1
  const frames = inspector(viewer).getByRole('list', { name: 'Stack frames' }).getByRole('button')
  await expect(frames.first()).toHaveText(`OrderService.CreateAsyncMinimalApiSample/Orders/OrderService.cs:${line}`)
  await expect(frames.first()).toHaveAttribute('aria-pressed', 'true')
  await expect(inspector(viewer).getByText('Thrown here')).toBeVisible()
  await expect(inspector(viewer).locator('.cth-thrown')).toBeInViewport()
  await expect(inspector(viewer).locator('.monaco-editor')).toContainText('Out of stock')

  await inspector(viewer).getByRole('button', { name: 'Open in code-server' }).click()
  await expect(inspector(viewer).getByRole('status')).toHaveText(/^Opened .*OrderService\.cs:\d+ in code-server$/)
  expect(readFileSync(recorderFile, 'utf8').trim().split('\n')).toEqual(['-r', '-g', `${file}:${line}`])

  await frames.filter({ hasText: 'OrderEndpoints.CreateOrder' }).click()
  await expect(inspector(viewer).getByText('Called from here')).toBeVisible()
  await expect(inspector(viewer).locator('.monaco-editor')).toContainText('CreateOrder')
})

test('a bare XMLHttpRequest after a click is linked by timing', async ({ context }) => {
  const { shop, viewer } = await openBoth(context)

  await shop.evaluate(() => {
    const button = document.createElement('button')
    button.type = 'button'
    button.textContent = 'Load products with XHR'
    button.addEventListener('click', () => {
      const xhr = new XMLHttpRequest()
      xhr.open('GET', '/api/products')
      xhr.send()
    })
    document.querySelector('.actions')!.appendChild(button)
  })

  await shop.getByRole('button', { name: 'Load products with XHR' }).click()
  await expect(trace(viewer).getByText('Load products with XHR', { exact: true }).first()).toBeVisible()
  await expect(trace(viewer).getByText('linked by timing').first()).toBeVisible()
  await expect(rows(viewer).filter({ hasText: 'browser-request' }).first()).toBeVisible()
  await expect(rows(viewer).filter({ hasText: 'GET /api/products' }).first()).toBeVisible()
})

test('Refresh products is linked by timing; Axios with ix.axiosConfig() is linked explicitly', async ({ context }) => {
  const { shop, viewer } = await openBoth(context)

  await shop.getByRole('button', { name: 'Refresh products' }).click()
  await expect(trace(viewer).getByText('Refresh products', { exact: true }).first()).toBeVisible()
  await expect(trace(viewer).getByText('linked by timing').first()).toBeVisible()

  await shop.getByRole('button', { name: 'Create Order (Axios)' }).click()
  await expect(shop.getByRole('status')).toHaveText('Order created with Axios (HTTP 201)')
  await expect(trace(viewer).getByText('Create order (Axios)', { exact: true }).first()).toBeVisible()
  await expect(trace(viewer).getByText('linked by timing')).toHaveCount(0)
  await expect(rows(viewer).filter({ hasText: 'handler' })).toHaveCount(1)
})

test('Open in code-server hands the editor the declaration line, as one argument', async ({ context }) => {
  rmSync(recorderFile, { force: true })
  const { shop, viewer } = await openBoth(context)
  await shop.getByRole('button', { name: 'Create Order', exact: true }).click()
  await expect(trace(viewer).getByText('Create order', { exact: true }).first()).toBeVisible()
  await rowOf(viewer, 'handler').click()

  await inspector(viewer).getByRole('button', { name: 'Open in code-server' }).click()

  await expect(inspector(viewer).getByRole('status')).toHaveText(/^Opened .*OrderEndpoints\.cs:\d+ in code-server$/)
  const file = `${repo}/samples/MinimalApiSample/Orders/OrderEndpoints.cs`
  const line = readFileSync(file, 'utf8').split('\n').findIndex(l => l.includes('public static async Task<IResult> CreateOrder(')) + 1
  expect(readFileSync(recorderFile, 'utf8').trim().split('\n')).toEqual(['-r', '-g', `${file}:${line}`])
})

test('the app origin can send spans to the collector but cannot reach its other APIs', async ({ request }) => {
  expect((await request.post(`${urls.app}click-to-handler/v1/traces`, { data: { resourceSpans: [] } })).status()).toBe(200)
  // Anything else under click-to-handler/ must not reach the collector (Vite answers unknown paths with the app's HTML).
  for (const path of ['click-to-handler/api/session', 'click-to-handler/api/traces', 'click-to-handler/api/info']) {
    const response = await request.get(`${urls.app}${path}`)
    expect(response.headers()['content-type'] ?? '', path).not.toContain('application/json')
    expect(await response.text(), path).not.toContain('"token"')
  }
})

test('Monaco and source work with every outside request blocked', async ({ context }) => {
  const blocked: string[] = []
  await context.route('**/*', route => {
    const host = new URL(route.request().url()).hostname
    if (host === '127.0.0.1' || host === 'localhost') return route.continue()
    blocked.push(route.request().url())
    return route.abort()
  })
  const { shop, viewer } = await openBoth(context)
  await shop.getByRole('button', { name: 'Create Order', exact: true }).click()
  await expect(trace(viewer).getByText('Create order', { exact: true }).first()).toBeVisible()

  await rowOf(viewer, 'handler').click()

  await expect(inspector(viewer).locator('.monaco-editor')).toContainText('CreateOrder')
  expect(blocked).toEqual([])
})
