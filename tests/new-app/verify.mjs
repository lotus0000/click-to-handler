import assert from 'node:assert/strict'
import { createRequire } from 'node:module'
import { dirname, join, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'

const [appUrl, collectorUrl] = process.argv.slice(2)
if (!appUrl || !collectorUrl) {
  console.error('Usage: node verify.mjs <appUrl> <collectorUrl>')
  process.exit(2)
}

const repoRoot = resolve(dirname(fileURLToPath(import.meta.url)), '../..')
const req = createRequire(join(repoRoot, 'tests', 'e2e', 'package.json'))
const { chromium } = req('@playwright/test')

function flattenNodes(nodes, out = []) {
  for (const node of nodes ?? []) {
    out.push(node)
    if (Array.isArray(node.children)) flattenNodes(node.children, out)
  }
  return out
}

const browser = await chromium.launch({ headless: true })
try {
  const page = await browser.newPage()
  await page.goto(appUrl, { waitUntil: 'networkidle' })
  await page.getByRole('button', { name: 'Say Hello' }).click()
  await page.getByRole('status').filter({ hasText: 'hello' }).waitFor({ timeout: 15_000 })

  const deadline = Date.now() + 20_000
  let matched = null
  let lastSummaries = []

  while (Date.now() < deadline && !matched) {
    const tracesRes = await fetch(`${collectorUrl}/api/traces`)
    if (tracesRes.ok) {
      const summaries = await tracesRes.json()
      lastSummaries = summaries
      for (const summary of summaries) {
        const detailRes = await fetch(`${collectorUrl}/api/traces/${summary.traceId}`)
        if (!detailRes.ok) continue
        const trace = await detailRes.json()
        const nodes = flattenNodes(trace.roots ?? [])
        const kinds = new Set(nodes.map(n => n.kind))
        if (
          kinds.has('interaction') &&
          kinds.has('browser-request') &&
          kinds.has('server') &&
          kinds.has('endpoint') &&
          kinds.has('database')
        ) {
          matched = { summary, nodes }
          break
        }
      }
    }
    if (!matched) await new Promise(r => setTimeout(r, 250))
  }

  assert.ok(
    matched,
    `Expected one trace with interaction, browser-request, server, endpoint, and database; traces: ${JSON.stringify(lastSummaries)}`,
  )

  const interaction = matched.nodes.find(n => n.kind === 'interaction')
  const request = matched.nodes.find(n => n.kind === 'browser-request')
  const endpoint = matched.nodes.find(n => n.kind === 'endpoint')

  const calls = matched.nodes.filter(n => n.kind === 'database')

  assert.ok(interaction.span.name.includes('Say Hello'), `Unexpected interaction name: ${interaction.span.name}`)
  assert.ok(request.span.name.includes('/api/greet'), `Unexpected request name: ${request.span.name}`)
  assert.ok(endpoint.code?.function?.includes('Greet'), `Expected endpoint code.function to name Greet, got: ${endpoint.code?.function}`)

  // EF Core on SQLite: no Docker needed, so this runs on every system.
  assert.deepEqual(calls.map(n => n.span.name), ['SELECT Messages'])
  assert.equal(calls[0].span.parentSpanId, endpoint.span.spanId)
  assert.equal(calls[0].span.attributes['db.system.name'], 'sqlite')

  // Verify /api/source returns Greet's source with zero-option default source root.
  const srcUrl =
    `${collectorUrl}/api/source?assembly=${encodeURIComponent(endpoint.code.assembly)}` +
    `&token=${endpoint.code.token}&mvid=${encodeURIComponent(endpoint.code.mvid)}`
  const srcRes = await fetch(srcUrl)
  assert.equal(srcRes.status, 200, `Expected 200 from api/source, got ${srcRes.status}`)
  const src = await srcRes.json()
  assert.equal(src.location?.found, true, `Expected source found=true, got ${JSON.stringify(src)}`)
  assert.ok(src.text.includes('static async Task<IResult> Greet('), 'Endpoint source did not contain Greet()')

  console.log(
    `PASS  new-app trace ${matched.summary.traceId}: interaction("${interaction.span.name}") -> request("${request.span.name}") -> endpoint("${endpoint.code.function}") -> database("${calls[0].span.name}") + source`,
  )
} finally {
  await browser.close()
}
