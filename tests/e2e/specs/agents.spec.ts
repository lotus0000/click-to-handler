import { readFileSync } from 'node:fs'
import { expect, test } from '@playwright/test'
import { connectMcp } from '../../../scripts/mcp-client.mjs'
import { repo, urls } from '../env'

const lineOf = (file: string, text: string) =>
  readFileSync(`${repo}/samples/${file}`, 'utf8').split('\n').findIndex(l => l.includes(text)) + 1

test('an agent reads over MCP what "Create Order (out of stock)" did', async ({ page }) => {
  const mcp = await connectMcp('dotnet', [
    'run', '--no-build', '--project', `${repo}/src/ClickToHandler.Collector`, '--', 'mcp', '--urls', urls.viewer.replace(/\/$/, ''),
  ])
  try {
    await page.goto(urls.app)
    await expect(page.getByRole('cell', { name: 'KB-01' })).toBeVisible()
    const next = mcp.call('wait_for_click', { timeout_seconds: 60, contains: 'out of stock' })
    await page.waitForTimeout(1000)
    await page.getByRole('button', { name: 'Create Order (out of stock)' }).click()
    await expect(page.getByRole('status')).toHaveText('Order failed (HTTP 500)')
    const waited = await next
    const { text, isError } = await mcp.call('get_trace')

    expect(isError).toBe(false)
    expect(waited.text.split('\n')[0]).toMatch(/^"Create order \(out of stock\)" → POST \/api\/orders → 500, /)
    const handler = `MinimalApiSample/Orders/OrderEndpoints.cs:${lineOf('MinimalApiSample/Orders/OrderEndpoints.cs', 'Task<IResult> CreateOrder(')}`
    const thrown = `MinimalApiSample/Orders/OrderService.cs:${lineOf('MinimalApiSample/Orders/OrderService.cs', 'Out of stock')}`
    expect(text).toContain(`FAILED in handler OrderEndpoints.CreateOrder, ${handler}\n  InvalidOperationException: "Out of stock: MON-27"\n  at OrderService.CreateAsync, ${thrown}\n`)
    expect(text).toContain('click "Create order (out of stock)"')
    expect(text).toContain('database SELECT products')
    expect((await mcp.close()).code).toBe(0)
  } finally {
    mcp.kill()
  }
})
