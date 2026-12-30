import { createRequire } from 'node:module'
import path from 'node:path'
import { performance } from 'node:perf_hooks'
import { fileURLToPath } from 'node:url'

const __dirname = path.dirname(fileURLToPath(import.meta.url))
const repoRoot = path.resolve(__dirname, '..')
const viewerDir = path.join(repoRoot, 'src/viewer')
const requireFromViewer = createRequire(path.join(viewerDir, 'package.json'))

const { createServer } = requireFromViewer('vite')
const { JSDOM } = requireFromViewer('jsdom')

const args = process.argv.slice(2)
const jsonOnly = args.includes('--json')
const filterIdx = args.indexOf('--filter')
const filter = filterIdx >= 0 ? args[filterIdx + 1] : null
const srcIdx = args.indexOf('--src')
const viewerSrcDir = srcIdx >= 0 ? path.resolve(args[srcIdx + 1]) : path.join(viewerDir, 'src')

// Set up minimal jsdom globals for React component rendering benchmarks.
const dom = new JSDOM('<!doctype html><html><body><div id="root"></div></body></html>', { url: 'http://127.0.0.1:4318/' })
globalThis.window = dom.window
globalThis.document = dom.window.document
Object.defineProperty(globalThis, 'navigator', { value: dom.window.navigator, configurable: true })
globalThis.HTMLElement = dom.window.HTMLElement
globalThis.SVGElement = dom.window.SVGElement
globalThis.Element = dom.window.Element
globalThis.Node = dom.window.Node
globalThis.MutationObserver = dom.window.MutationObserver
globalThis.getComputedStyle = dom.window.getComputedStyle
globalThis.requestAnimationFrame = cb => setTimeout(() => cb(performance.now()), 0)
globalThis.cancelAnimationFrame = id => clearTimeout(id)
if (!globalThis.ResizeObserver) {
  globalThis.ResizeObserver = class {
    observe() {}
    unobserve() {}
    disconnect() {}
  }
}

const server = await createServer({
  root: viewerDir,
  configFile: path.join(viewerDir, 'vite.config.ts'),
  resolve: { alias: { '@': viewerSrcDir } },
  logLevel: 'silent',
  server: { middlewareMode: true, hmr: false, fs: { allow: [repoRoot, viewerSrcDir] } },
  optimizeDeps: { noDiscovery: true },
})

try {
  const treeMod = await server.ssrLoadModule(path.join(viewerSrcDir, 'model/tree.ts'))
  const activityMod = await server.ssrLoadModule(path.join(viewerSrcDir, 'model/activity.ts'))
  const React = requireFromViewer('react')
  const { renderToStaticMarkup } = requireFromViewer('react-dom/server')
  const { ExecutionTree } = await server.ssrLoadModule(path.join(viewerSrcDir, 'components/ExecutionTree.tsx'))
  const { ActivityList } = await server.ssrLoadModule(path.join(viewerSrcDir, 'components/ActivityList.tsx'))
  const { ExplainView } = await server.ssrLoadModule(path.join(viewerSrcDir, 'components/ExplainView.tsx'))
  const { Inspector } = await server.ssrLoadModule(path.join(viewerSrcDir, 'components/Inspector.tsx'))

  const EPOCH = 1735689600000000000n

  function makeSpan(traceId, spanId, parentSpanId, name, kind, startMs, endMs, attrs = {}) {
    return {
      traceId,
      spanId,
      parentSpanId,
      name,
      kind,
      service: 'bench-api',
      scope: 'ClickToHandler.Components',
      startUnixNano: String(EPOCH + BigInt(startMs) * 1_000_000n),
      endUnixNano: String(EPOCH + BigInt(endMs) * 1_000_000n),
      durationMs: endMs - startMs,
      status: 'ok',
      statusMessage: null,
      attributes: attrs,
      events: [],
      resource: { 'service.name': 'bench-api', 'click_to_handler.sampling': 'click-to-handler' },
    }
  }

  function makeNode(span, kind, children = [], extra = {}) {
    return {
      span,
      kind,
      evidence: 'executed',
      correlation: extra.correlation ?? null,
      code: extra.code ?? null,
      gaps: extra.gaps ?? [],
      children,
    }
  }

  function makeDemoView() {
    const t = '00000000000000000000000000000001'
    const db1 = makeNode(makeSpan(t, '0000000000000006', '0000000000000005', 'SELECT products', 'client', 6, 14, { 'db.system.name': 'postgresql' }), 'database')
    const db2 = makeNode(makeSpan(t, '0000000000000007', '0000000000000005', 'UPDATE products', 'client', 16, 26, { 'db.system.name': 'postgresql' }), 'database')
    const db3 = makeNode(makeSpan(t, '0000000000000008', '0000000000000005', 'INSERT orders', 'client', 28, 42, { 'db.system.name': 'postgresql' }), 'database')
    const handler = makeNode(
      makeSpan(t, '0000000000000005', '0000000000000004', 'handler OrderEndpoints.CreateOrder', 'internal', 4, 45, { 'click_to_handler.component': 'handler' }),
      'handler',
      [db1, db2, db3],
      { code: { assembly: '/app/App.dll', mvid: 'm', token: 1, function: 'OrderEndpoints.CreateOrder', evidence: 'executed' } },
    )
    const endpoint = makeNode(
      makeSpan(t, '0000000000000004', '0000000000000003', 'endpoint POST /api/orders', 'internal', 3, 46, { 'click_to_handler.component': 'endpoint' }),
      'endpoint',
      [handler],
      { code: { assembly: '/app/App.dll', mvid: 'm', token: 1, function: 'OrderEndpoints.CreateOrder', evidence: 'routing' } },
    )
    const serverNode = makeNode(
      makeSpan(t, '0000000000000003', '0000000000000002', 'POST /api/orders', 'server', 2, 47, { 'http.request.method': 'POST', 'http.route': '/api/orders', 'http.response.status_code': 201 }),
      'server',
      [endpoint],
    )
    const fetchNode = makeNode(
      makeSpan(t, '0000000000000002', '0000000000000001', 'POST /api/orders', 'client', 1, 49, { 'http.request.method': 'POST', 'http.response.status_code': 201 }),
      'browser-request',
      [serverNode],
      { correlation: 'explicit' },
    )
    const ix = makeNode(
      makeSpan(t, '0000000000000001', null, 'interaction: Create Order', 'internal', 0, 50, { 'click_to_handler.interaction.name': 'Create Order' }),
      'interaction',
      [fetchNode],
      { correlation: 'explicit' },
    )
    return {
      summary: {
        traceId: t,
        startUnixNano: ix.span.startUnixNano,
        durationMs: 50,
        interaction: 'Create Order',
        correlation: 'explicit',
        method: 'POST',
        route: '/api/orders',
        statusCode: 201,
        hasError: false,
        spanCount: 8,
        sampling: 'click-to-handler',
      },
      roots: [ix],
      truncated: false,
      explanation: [
        { kind: 'entry', text: 'The interaction "Create Order" triggered this request (explicit link).', spanIds: ['0000000000000001'] },
        { kind: 'request', text: 'POST /api/orders returned 201 in 45.0 ms.', spanIds: ['0000000000000003'] },
        { kind: 'executed', text: 'Executed OrderEndpoints.CreateOrder (handler).', spanIds: ['0000000000000005'] },
        { kind: 'database', text: '3 database operations: SELECT products ×1, UPDATE products ×1, INSERT orders ×1.', spanIds: ['0000000000000006', '0000000000000007', '0000000000000008'] },
      ],
    }
  }

  function makeDeepView(count) {
    const t = '00000000000000000000000000000002'
    let child = null
    for (let i = count; i >= 1; i--) {
      const spanId = i.toString(16).padStart(16, '0')
      const parentId = i > 1 ? (i - 1).toString(16).padStart(16, '0') : null
      const span = makeSpan(t, spanId, parentId, i === 1 ? 'POST /api/deep' : `step-${i}`, i === 1 ? 'server' : 'internal', i, count * 2 - i + 10)
      child = makeNode(span, i === 1 ? 'server' : i === 3 ? 'handler' : 'internal', child ? [child] : [],
        i === 3 ? { code: { assembly: '/app/App.dll', mvid: 'm', token: 2, function: 'Deep.Run', evidence: 'executed' } } : {})
    }
    const explanation = [
      { kind: 'request', text: 'POST /api/deep returned 200.', spanIds: ['0000000000000001'] },
      { kind: 'executed', text: 'Executed Deep.Run (handler).', spanIds: ['0000000000000003'] },
      { kind: 'database', text: '100 database operations.', spanIds: Array.from({ length: 100 }, (_, i) => ((i + 1) * 50).toString(16).padStart(16, '0')) },
    ]
    return {
      summary: {
        traceId: t, startUnixNano: child.span.startUnixNano, durationMs: count * 2 + 10,
        interaction: null, correlation: null, method: 'POST', route: '/api/deep', statusCode: 200,
        hasError: false, spanCount: count, sampling: 'click-to-handler',
      },
      roots: [child],
      truncated: false,
      explanation,
    }
  }

  function makeWideView(count) {
    const t = '00000000000000000000000000000003'
    const kids = []
    for (let i = 4; i <= count; i++) {
      const spanId = i.toString(16).padStart(16, '0')
      const span = makeSpan(t, spanId, '0000000000000003', i % 5 === 0 ? 'SELECT orders' : `work-${i}`, i % 5 === 0 ? 'client' : 'internal', (i - 4) * 2 + 3, (i - 4) * 2 + 4)
      kids.push(makeNode(span, i % 5 === 0 ? 'database' : 'internal'))
    }
    const handler = makeNode(
      makeSpan(t, '0000000000000003', '0000000000000002', 'handler Batch.Run', 'internal', 2, count * 2 + 98),
      'handler',
      kids,
      { code: { assembly: '/app/App.dll', mvid: 'm', token: 3, function: 'Batch.Run', evidence: 'executed' } },
    )
    const endpoint = makeNode(makeSpan(t, '0000000000000002', '0000000000000001', 'endpoint POST /api/batch', 'internal', 1, count * 2 + 99), 'endpoint', [handler])
    const root = makeNode(makeSpan(t, '0000000000000001', null, 'POST /api/batch', 'server', 0, count * 2 + 100), 'server', [endpoint])
    const explanation = [
      { kind: 'request', text: 'POST /api/batch returned 200.', spanIds: ['0000000000000001'] },
      { kind: 'executed', text: 'Executed Batch.Run (handler).', spanIds: ['0000000000000003'] },
      { kind: 'database', text: '999 database operations.', spanIds: kids.filter(k => k.kind === 'database').slice(0, 200).map(k => k.span.spanId) },
    ]
    return {
      summary: {
        traceId: t, startUnixNano: root.span.startUnixNano, durationMs: count * 2 + 100,
        interaction: null, correlation: null, method: 'POST', route: '/api/batch', statusCode: 200,
        hasError: false, spanCount: count, sampling: 'click-to-handler',
      },
      roots: [root],
      truncated: false,
      explanation,
    }
  }

  function makeSummaries(n) {
    return Array.from({ length: n }, (_, i) => ({
      traceId: (i + 1).toString(16).padStart(32, '0'),
      startUnixNano: String(EPOCH + BigInt(i) * 10_000_000n),
      durationMs: 25 + (i % 250),
      interaction: i % 2 === 0 ? `Action ${i}` : null,
      correlation: i % 2 === 0 ? 'explicit' : null,
      method: i % 3 === 0 ? 'POST' : 'GET',
      route: i % 3 === 0 ? '/api/orders' : '/api/products',
      statusCode: i % 20 === 0 ? 500 : 200,
      hasError: i % 20 === 0,
      spanCount: 20,
      sampling: 'click-to-handler',
    }))
  }

  const demo = makeDemoView()
  const deep2k = makeDeepView(2000)
  const wide2k = makeWideView(2000)
  const deep5k = makeDeepView(5000)
  const wide5k = makeWideView(5000)
  const summaries500 = makeSummaries(500)
  const liveBatch50 = makeSummaries(50).map((s, i) => ({
    ...s,
    traceId: (i + 480).toString(16).padStart(32, '0'),
    startUnixNano: String(EPOCH + BigInt(600 + i) * 10_000_000n),
  }))

  const results = []
  const percentile = (sorted, p) => {
    const idx = p * (sorted.length - 1)
    const lo = Math.floor(idx)
    const hi = Math.ceil(idx)
    return lo === hi ? sorted[lo] : sorted[lo] + (sorted[hi] - sorted[lo]) * (idx - lo)
  }
  const fmtUs = us => us >= 1_000_000 ? `${(us / 1_000_000).toFixed(2)} s` : us >= 1_000 ? `${(us / 1_000).toFixed(2)} ms` : `${us.toFixed(1)} us`

  function runBench(name, fn, { warmup = 5, samples = 11, iters = 1 } = {}) {
    if (filter && !name.toLowerCase().includes(filter.toLowerCase())) return
    try {
      for (let i = 0; i < warmup; i++) for (let j = 0; j < iters; j++) fn()
      const times = []
      for (let s = 0; s < samples; s++) {
        const t0 = performance.now()
        for (let j = 0; j < iters; j++) fn()
        const t1 = performance.now()
        times.push(((t1 - t0) * 1000) / iters)
      }
      times.sort((a, b) => a - b)
      const row = {
        Name: name,
        MedianUs: percentile(times, 0.5),
        MinUs: times[0],
        MaxUs: times[times.length - 1],
        P25Us: percentile(times, 0.25),
        P75Us: percentile(times, 0.75),
        AllocBytes: 0,
        IterationsPerSample: iters,
        Samples: samples,
      }
      results.push(row)
      if (!jsonOnly) {
        console.log(
          `${name.padEnd(44)} median=${fmtUs(row.MedianUs).padStart(10)}  iqr=[${fmtUs(row.P25Us).padStart(9)}..${fmtUs(row.P75Us).padStart(9)}]  range=[${fmtUs(row.MinUs).padStart(9)}..${fmtUs(row.MaxUs).padStart(9)}]`,
        )
      }
    } catch (err) {
      const row = { Name: name, Error: String(err), MedianUs: -1, MinUs: -1, MaxUs: -1, P25Us: -1, P75Us: -1, AllocBytes: 0 }
      results.push(row)
      if (!jsonOnly) console.log(`${name.padEnd(44)} ERROR: ${err instanceof Error ? err.message : String(err)}`)
    }
  }

  if (!jsonOnly) console.log('=== click-to-handler Viewer Benchmarks ===')

  const emptySet = new Set()
  const deep2kLeafId = (2000).toString(16).padStart(16, '0')
  const deepLeafId = (5000).toString(16).padStart(16, '0')

  runBench('viewer/model-rows-demo-8spans', () => {
    const { origin } = treeMod.traceBounds(demo.roots)
    treeMod.rows(demo.roots, emptySet, 200, origin)
  }, { warmup: 20, samples: 15, iters: 500 })

  runBench('viewer/model-rows-deep-2000spans', () => {
    const { origin } = treeMod.traceBounds(deep2k.roots)
    treeMod.rows(deep2k.roots, emptySet, 200, origin)
  }, { warmup: 5, samples: 11, iters: 5 })

  runBench('viewer/model-rows-wide-2000spans', () => {
    const { origin } = treeMod.traceBounds(wide2k.roots)
    treeMod.rows(wide2k.roots, emptySet, 200, origin)
  }, { warmup: 5, samples: 11, iters: 5 })

  runBench('viewer/model-rows-deep-5000spans', () => {
    const { origin } = treeMod.traceBounds(deep5k.roots)
    treeMod.rows(deep5k.roots, emptySet, 200, origin)
  }, { warmup: 5, samples: 11, iters: 3 })

  runBench('viewer/model-rows-wide-5000spans', () => {
    const { origin } = treeMod.traceBounds(wide5k.roots)
    treeMod.rows(wide5k.roots, emptySet, 200, origin)
  }, { warmup: 5, samples: 11, iters: 3 })

  runBench('viewer/model-index+find-deep-2000', () => {
    const idx = treeMod.indexTree(deep2k.roots)
    idx.byId.get(deep2kLeafId)
    idx.parentById.get(deep2kLeafId)
  }, { warmup: 5, samples: 11, iters: 10 })

  runBench('viewer/model-index+find-deep-5000', () => {
    const idx = treeMod.indexTree(deep5k.roots)
    idx.byId.get(deepLeafId)
    idx.parentById.get(deepLeafId)
  }, { warmup: 5, samples: 11, iters: 5 })

  runBench('viewer/live-merge-500+50summaries', () => {
    activityMod.mergeSummaries(summaries500, liveBatch50)
  }, { warmup: 10, samples: 15, iters: 20 })

  runBench('viewer/filter-500summaries', () => {
    summaries500.filter(s => activityMod.matchesTerm(s, 'orders'))
  }, { warmup: 20, samples: 15, iters: 100 })

  // React SSR markup render benchmarks (measures React component tree build + JSX cost cleanly in Node)
  runBench('viewer/render-tree-demo-8spans', () => {
    renderToStaticMarkup(React.createElement(ExecutionTree, { view: demo, selected: '0000000000000005', onSelect: () => {}, slowMs: 200 }))
  }, { warmup: 10, samples: 15, iters: 50 })

  runBench('viewer/render-tree-wide-2000spans', () => {
    renderToStaticMarkup(React.createElement(ExecutionTree, { view: wide2k, selected: '0000000000000003', onSelect: () => {}, slowMs: 200 }))
  }, { warmup: 3, samples: 11, iters: 2 })

  runBench('viewer/render-tree-deep-2000spans', () => {
    renderToStaticMarkup(React.createElement(ExecutionTree, { view: deep2k, selected: '0000000000000003', onSelect: () => {}, slowMs: 200 }))
  }, { warmup: 3, samples: 11, iters: 2 })

  runBench('viewer/render-tree-wide-5000spans', () => {
    renderToStaticMarkup(React.createElement(ExecutionTree, { view: wide5k, selected: '0000000000000003', onSelect: () => {}, slowMs: 200 }))
  }, { warmup: 2, samples: 9, iters: 1 })

  runBench('viewer/render-tree-deep-5000spans', () => {
    renderToStaticMarkup(React.createElement(ExecutionTree, { view: deep5k, selected: '0000000000000003', onSelect: () => {}, slowMs: 200 }))
  }, { warmup: 2, samples: 9, iters: 1 })

  runBench('viewer/render-activity-500traces', () => {
    renderToStaticMarkup(React.createElement(ActivityList, { summaries: summaries500, selected: summaries500[0].traceId, filter: '', onFilter: () => {}, onSelect: () => {} }))
  }, { warmup: 3, samples: 11, iters: 2 })

  runBench('viewer/render-explain-wide-2000spans', () => {
    renderToStaticMarkup(React.createElement(ExplainView, { view: wide2k, onSelectSpan: () => {} }))
  }, { warmup: 3, samples: 11, iters: 3 })

  runBench('viewer/render-explain-wide-5000spans', () => {
    renderToStaticMarkup(React.createElement(ExplainView, { view: wide5k, onSelectSpan: () => {} }))
  }, { warmup: 3, samples: 11, iters: 1 })

  runBench('viewer/render-inspector-deep-2000spans', () => {
    renderToStaticMarkup(React.createElement(Inspector, { view: deep2k, spanId: deep2kLeafId, info: null, dark: false, onSelect: () => {} }))
  }, { warmup: 5, samples: 11, iters: 10 })

  runBench('viewer/render-inspector-deep-5000spans', () => {
    renderToStaticMarkup(React.createElement(Inspector, { view: deep5k, spanId: deepLeafId, info: null, dark: false, onSelect: () => {} }))
  }, { warmup: 5, samples: 11, iters: 5 })

  if (jsonOnly) console.log(JSON.stringify(results, null, 2))
} finally {
  await server.close()
}
