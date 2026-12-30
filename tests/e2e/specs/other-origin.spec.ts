import { expect, test } from '@playwright/test'
import { urls } from '../env'

test('a click whose request goes to an API on another port is recorded, and the request still succeeds', async ({ context }) => {
  const page = await context.newPage()
  await page.goto(urls.app)
  await expect(page.getByRole('cell', { name: 'KB-01' })).toBeVisible()
  const viewer = await context.newPage()
  await viewer.goto(urls.viewer)
  await expect(viewer.getByRole('status', { name: 'Live connection' })).toHaveText(/Live/)

  // JSON makes the browser ask first (a CORS preflight). The API's policy allows "content-type" and nothing else.
  await page.evaluate(api => {
    const button = document.createElement('button')
    button.textContent = 'Reserve'
    button.addEventListener('click', async () => {
      try {
        const response = await fetch(`${api}api/reservations`, { method: 'POST', headers: { 'content-type': 'application/json' }, body: '{}' })
        button.textContent = `Reserved (HTTP ${response.status})`
      } catch (error) {
        button.textContent = String(error)
      }
    })
    document.querySelector('.actions')!.appendChild(button)
  }, urls.otherOrigin)
  const sent = page.waitForRequest(r => r.url().endsWith('/api/reservations') && r.method() === 'POST')
  await page.getByRole('button', { name: 'Reserve' }).click()
  await expect(page.getByRole('button', { name: 'Reserved (HTTP 200)' })).toBeVisible()
  expect(await (await sent).headerValue('traceparent')).toBeNull()

  const origin = urls.otherOrigin.replace(/\/$/, '')
  const activity = viewer.getByRole('complementary', { name: 'Recent activity' }).getByRole('button')
  await expect(activity.filter({ hasText: 'OPTIONS' })).toHaveCount(1)
  await expect(activity.filter({ hasText: 'No interaction' }).filter({ hasText: 'POST /api/reservations' })).toHaveCount(1)
  // Neither the preflight nor the server's own entry takes the place of the click.
  const trace = viewer.getByRole('main', { name: 'Trace' })
  await expect(trace.getByText('Reserve', { exact: true }).first()).toBeVisible()
  await expect(trace.getByText(`POST ${origin}/api/reservations`).first()).toBeVisible()
  await expect(viewer.getByRole('complementary', { name: 'Inspector' })).toContainText(
    `This request went to ${origin}, another origin, so its server steps are a separate entry.`)

  const latest = await (await viewer.request.get(`${urls.viewer}api/agent/traces/latest`)).text()
  expect(latest).toMatch(/^"Reserve" → POST http/)
})
