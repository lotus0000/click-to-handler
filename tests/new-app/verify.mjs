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
          kinds.has('handler')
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
    `Expected one trace with interaction, browser-request, server, endpoint, and handler; traces: ${JSON.stringify(lastSummaries)}`,
  )

  const interaction = matched.nodes.find(n => n.kind === 'interaction')
  const request = matched.nodes.find(n => n.kind === 'browser-request')
  const endpoint = matched.nodes.find(n => n.kind === 'endpoint')
  const handler = matched.nodes.find(n => n.kind === 'handler')

  assert.ok(interaction.span.name.includes('Say Hello'), `Unexpected interaction name: ${interaction.span.name}`)
  assert.ok(request.span.name.includes('/api/greet'), `Unexpected request name: ${request.span.name}`)
  assert.ok(endpoint, 'Missing endpoint span')
  assert.ok(handler.code?.function?.includes('Greet'), `Unexpected handler function: ${handler.code?.function}`)

  // Also verify source lookup works with zero-option default source root.
  const srcUrl =
    `${collectorUrl}/api/source?assembly=${encodeURIComponent(handler.code.assemblyPath)}` +
    `&token=${handler.code.token}&mvid=${encodeURIComponent(handler.code.mvid)}`
  const srcRes = await fetch(srcUrl)
  assert.equal(srcRes.status, 200, `Expected 200 from api/source, got ${srcRes.status}`)
  const src = await srcRes.json()
  assert.equal(src.status, 'ok', `Expected source status ok, got ${JSON.stringify(src)}`)
  assert.ok(src.text.includes('static IResult Greet()'), 'Handler source did not contain Greet()')

  console.log(
    `PASS  new-app trace ${matched.summary.traceId}: interaction("${interaction.span.name}") -> request("${request.span.name}") -> endpoint -> handler("${handler.code.function}") + source`,
  )
} finally {
  await browser.close()
}
