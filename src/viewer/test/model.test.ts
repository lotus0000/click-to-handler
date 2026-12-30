import { describe, expect, it } from 'vitest'
import type { CodeRef, NodeView, TraceSummary } from '../src/api/types'
import { followTarget, hasServer, matchesTerm, MAX_TRACES, mergeSummaries, requestText, statusTone } from '../src/model/activity'
import { clock, formatMs, offsetMs, shortId } from '../src/model/time'
import { defaultSelection, findNode, indexTree, isError, rows, spansWithRecordedMethodBelow, traceBounds, treeSpanName } from '../src/model/tree'
import { failure, heuristic, otherOrigin, otherOriginSummaries, success, summaries } from './support'

const summary = (traceId: string, startUnixNano: string, server = true): TraceSummary => ({
  traceId, startUnixNano, durationMs: 1, interaction: null, correlation: null,
  method: server ? 'GET' : null, route: server ? '/x' : null, statusCode: server ? 200 : null,
  hasError: false, spanCount: 1, sampling: 'click-to-handler', otherOrigin: null,
})

describe('time', () => {
  it('offsets keep microsecond precision at real epochs', () => {
    const origin = BigInt('1700000000123456789')
    expect(offsetMs('1700000000123457789', origin)).toBe(0.001)
    expect(offsetMs('1700000000223456789', origin)).toBe(100)
  })

  it('formats durations, clock times and ids', () => {
    expect(formatMs(95.34)).toBe('95.3 ms')
    expect(formatMs(1534)).toBe('1.53 s')
    expect(clock('1700000000066000000')).toBe('22:13:20')
    expect(clock('1700000000066000000', true)).toBe('22:13:20.066')
    expect(shortId('4bf92f3577b34da6a3ce929d0e0e4736')).toBe('4bf92f35…0e4736')
    expect(shortId('00f067aa0ba902b7')).toBe('00f067aa0ba902b7')
  })
})

describe('activity', () => {
  it('merges by trace id, newest first, replacing older copies', () => {
    const merged = mergeSummaries([summary('a', '100'), summary('b', '200')], [{ ...summary('a', '100'), spanCount: 9 }, summary('c', '150')])
    expect(merged.map(s => s.traceId)).toEqual(['b', 'c', 'a'])
    expect(merged.find(s => s.traceId === 'a')!.spanCount).toBe(9)
  })

  it(`keeps at most ${MAX_TRACES} traces`, () => {
    const many = Array.from({ length: MAX_TRACES + 20 }, (_, i) => summary(`t${i}`, String(1000 + i)))
    const merged = mergeSummaries([], many)
    expect(merged).toHaveLength(MAX_TRACES)
    expect(merged[0].traceId).toBe(`t${MAX_TRACES + 19}`)
  })

  it('follows the newest trace that reached the backend', () => {
    expect(followTarget(mergeSummaries([], [summary('old', '1'), summary('browser-only', '3', false), summary('new', '2')]))).toBe('new')
    expect(followTarget([summary('browser-only', '3', false)])).toBeNull()
    expect(hasServer(summaries.find(s => s.traceId === heuristic.summary.traceId)!)).toBe(true)
  })

  it('follows the click whose request went to another origin, not the entry of the server or its preflight', () => {
    const click = otherOrigin.summary
    const list = mergeSummaries([], otherOriginSummaries)
    expect(list).toHaveLength(3)
    expect(list[0].traceId).not.toBe(click.traceId)
    expect(followTarget(list)).toBe(click.traceId)
    // A request long after the click is followed as usual.
    const later = { ...summary('later', String(BigInt(click.startUnixNano) + 5_000_000_000n)) }
    expect(followTarget(mergeSummaries(list, [later]))).toBe('later')
  })

  it('never follows an accepted CORS preflight; a refused one counts', () => {
    const preflight = (statusCode: number) => ({ ...summary('preflight', '9'), method: 'OPTIONS', route: null, statusCode })
    expect(followTarget([preflight(204), summary('real', '1')])).toBe('real')
    expect(followTarget([preflight(204)])).toBeNull()
    expect(followTarget([preflight(403), summary('real', '1')])).toBe('preflight')
  })

  it('names the other origin a request went to, with the status the browser saw', () => {
    expect(requestText(otherOrigin.summary)).toBe('POST https://localhost:7042/api/orders')
    expect(requestText(otherOrigin.summary, true)).toBe('POST localhost:7042/api/orders')
    expect(statusTone(otherOrigin.summary)).toBe('ok')
    expect(matchesTerm(otherOrigin.summary, 'localhost:7042')).toBe(true)
    expect(findNode(otherOrigin.roots, defaultSelection(otherOrigin.roots)!)!.kind).toBe('browser-request')
  })

  it('filters on interaction, request, status and trace id without throwing on missing fields', () => {
    const s = success.summary
    expect(matchesTerm(s, 'create')).toBe(true)
    expect(matchesTerm(s, '/api/orders')).toBe(true)
    expect(matchesTerm(s, '201')).toBe(true)
    expect(matchesTerm(s, s.traceId.slice(0, 6))).toBe(true)
    expect(matchesTerm(s, 'nothing-like-this')).toBe(false)
    expect(matchesTerm(s, '')).toBe(true)
    expect(matchesTerm({ ...s, interaction: undefined as unknown as null, traceId: undefined as unknown as string }, 'xyz')).toBe(false)
  })

  it('status tone reflects errors, client errors and missing status', () => {
    expect(statusTone(success.summary)).toBe('ok')
    expect(statusTone(failure.summary)).toBe('error')
    expect(statusTone({ ...success.summary, statusCode: 404 })).toBe('warn')
    expect(statusTone(summary('x', '1', false))).toBe('unknown')
  })
})

describe('tree', () => {
  it('flattens in time order with depth, offsets and bounds', () => {
    const bounds = traceBounds(success.roots)
    const list = rows(success.roots, new Set(), 200, bounds.origin)
    expect(list.map(r => [r.node.kind, r.depth])).toEqual([
      ['interaction', 0], ['browser-request', 1], ['server', 2], ['endpoint', 3], ['handler', 4],
      ['database', 5], ['database', 5], ['http-client', 5],
    ])
    expect(list[0].offsetMs).toBe(0)
    expect(list[4].offsetMs).toBe(4)
    expect(bounds.totalMs).toBe(62)
  })

  it('collapsing a node hides its descendants only', () => {
    const handler = rows(success.roots, new Set(), 200)[4].node
    const list = rows(success.roots, new Set([handler.span.spanId]), 200)
    expect(list.map(r => r.node.kind)).toEqual(['interaction', 'browser-request', 'server', 'endpoint', 'handler'])
    expect(list[4].hasChildren).toBe(true)
  })

  it('marks errors (status, exception, 5xx) and slow spans', () => {
    const list = rows(failure.roots, new Set(), 20)
    const byKind = (kind: string) => list.find(r => r.node.kind === kind)!
    expect(byKind('handler').error).toBe(true)
    expect(byKind('server').error).toBe(true)
    expect(byKind('database').error).toBe(false)
    expect(byKind('browser-request').slow).toBe(true)
    expect(byKind('database').slow).toBe(false)
    expect(isError(byKind('handler').node)).toBe(true)
    const okWithException = { ...byKind('database').node, span: { ...byKind('database').node.span, events: [{ name: 'exception', timeUnixNano: '0', attributes: {} }] } }
    expect(isError(okWithException)).toBe(false)
  })

  it('indexes nodes and parents, finds nodes, and picks a sensible default selection', () => {
    const handler = rows(success.roots, new Set(), 200)[4].node
    const database = rows(success.roots, new Set(), 200)[5].node
    const index = indexTree(success.roots)
    expect(findNode(success.roots, handler.span.spanId)).toBe(handler)
    expect(index.byId.get(handler.span.spanId)).toBe(handler)
    const chain: string[] = []
    for (let cur = index.parentById.get(database.span.spanId); cur; cur = index.parentById.get(cur.span.spanId)) chain.push(cur.kind)
    expect(chain.reverse()).toEqual(['interaction', 'browser-request', 'server', 'endpoint', 'handler'])
    expect(defaultSelection(success.roots)).toBe(handler.span.spanId)
    // No executed method in the heuristic trace, but the endpoint has a method from routing: pick it before the server span.
    const heuristicEndpoint = rows(heuristic.roots, new Set(), 200).find(r => r.node.kind === 'endpoint')!.node
    expect(defaultSelection(heuristic.roots)).toBe(heuristicEndpoint.span.spanId)
    // Without any method identity at all, fall back to the first server span.
    const stripCode = (n: NodeView): NodeView => ({ ...n, code: null, children: n.children.map(stripCode) })
    const noCodeRoots = heuristic.roots.map(stripCode)
    expect(findNode(noCodeRoots, defaultSelection(noCodeRoots)!)!.kind).toBe('server')
  })

  it('drops repeated kind prefixes for tree display without touching unrelated names', () => {
    expect(treeSpanName('interaction', 'interaction: Create order')).toBe('Create order')
    expect(treeSpanName('endpoint', 'endpoint POST /api/orders')).toBe('POST /api/orders')
    expect(treeSpanName('endpoint', 'endpoint HTTP: POST /api/orders => CreateOrder')).toBe('POST /api/orders => CreateOrder')
    expect(treeSpanName('endpoint', 'endpoint HTTP: POST /api/orders => CreateOrder', true)).toBe('POST /api/orders')
    expect(treeSpanName('endpoint', 'endpoint POST /api/orders', true)).toBe('POST /api/orders')
    expect(treeSpanName('handler', 'handler OrderEndpoints.CreateOrder', true)).toBe('OrderEndpoints.CreateOrder')
    expect(treeSpanName('action', 'action OrdersController.Create')).toBe('OrdersController.Create')
    expect(treeSpanName('internal', 'handler something')).toBe('handler something')
    expect(treeSpanName('endpoint', 'HTTP: POST /api/orders')).toBe('HTTP: POST /api/orders')
    expect(treeSpanName('handler', 'handler ')).toBe('handler ')
  })

  it('shortens only the display name that MVC gives a controller action', () => {
    const code = { ...success.roots[0].children[0].children[0].children[0].code!, assembly: '/app/bin/Shop.Api.dll', function: 'Shop.Api.Controllers.OrdersController.Create' }
    const tree = (name: string, c: CodeRef | null = code) => treeSpanName('endpoint', name, false, c)
    expect(tree('endpoint Shop.Api.Controllers.OrdersController.Create (Shop.Api)')).toBe('OrdersController.Create')
    expect(tree('endpoint Shop.Api.Controllers.OrdersController.Create (Shop.Api)', { ...code, assembly: 'C:\\app\\Shop.Api.dll' })).toBe('OrdersController.Create')
    for (const own of ['Create.An.Order (Shop.Api)', 'Shop.Api.Controllers.OrdersController.Create', 'Shop.Api.Controllers.OrdersController.Create (new)'])
      expect(tree(`endpoint ${own}`)).toBe(own)
    expect(tree('endpoint A.B.C (D)', null)).toBe('A.B.C (D)')
  })

  it('computes which spans have a handler or action below them in one pass', () => {
    const withMethod = spansWithRecordedMethodBelow(success.roots)
    const endpoint = rows(success.roots, new Set(), 200).find(r => r.node.kind === 'endpoint')!.node
    const handler = rows(success.roots, new Set(), 200).find(r => r.node.kind === 'handler')!.node
    expect(withMethod.has(endpoint.span.spanId)).toBe(true)
    expect(withMethod.has(handler.span.spanId)).toBe(false)

    const heuristicWithMethod = spansWithRecordedMethodBelow(heuristic.roots)
    const heuristicEndpoint = rows(heuristic.roots, new Set(), 200).find(r => r.node.kind === 'endpoint')!.node
    expect(heuristicWithMethod.has(heuristicEndpoint.span.spanId)).toBe(false)
  })

  it('stays fast on a 2,000-deep chain', () => {
    const base = success.roots[0]
    let node: NodeView = { ...base, children: [] }
    for (let i = 0; i < 2000; i++) node = { ...base, span: { ...base.span, spanId: `s${i}` }, children: [node] }
    const roots = [node]

    const started = performance.now()
    const { origin } = traceBounds(roots)
    rows(roots, new Set(), 200, origin)
    findNode(roots, base.span.spanId)
    indexTree(roots)
    spansWithRecordedMethodBelow(roots)
    defaultSelection(roots)
    expect(performance.now() - started).toBeLessThan(60)
  })

  it('handles nodes whose parent never arrived as extra roots', () => {
    expect(heuristic.roots.length).toBeGreaterThan(1)
    const orphan = heuristic.roots.find(r => r.gaps.some(g => g.kind === 'missing-parent'))!
    expect(indexTree(heuristic.roots).parentById.get(orphan.span.spanId)).toBeUndefined()
  })

  it('handles a 5,000-deep chain without overflowing the call stack', () => {
    const base = success.roots[0]
    let node: NodeView = { ...base, children: [] }
    for (let i = 0; i < 5000; i++) node = { ...base, span: { ...base.span, spanId: `d${i}` }, children: [node] }
    const list = rows([node], new Set(), 200)
    expect(list).toHaveLength(5001)
    expect(list[5000].depth).toBe(5000)
  })

  it('iterative rows/bounds match reference recursive implementation on 2,000 generated trees', () => {
    const base = success.roots[0]
    let seed = 1337
    const next = (max: number) => {
      seed = (seed * 1664525 + 1013904223) >>> 0
      return seed % max
    }
    const refRows = (roots: NodeView[], collapsed: ReadonlySet<string>, slowMs: number) => {
      const origin = traceBounds(roots).origin
      const out: ReturnType<typeof rows> = []
      const byStartBig = (a: NodeView, b: NodeView) => {
        const d = BigInt(a.span.startUnixNano) - BigInt(b.span.startUnixNano)
        return d < 0n ? -1 : d > 0n ? 1 : 0
      }
      const visit = (nodes: NodeView[], depth: number) => {
        for (const node of [...nodes].sort(byStartBig)) {
          out.push({
            node,
            depth,
            hasChildren: node.children.length > 0,
            offsetMs: offsetMs(node.span.startUnixNano, origin),
            durationMs: node.span.durationMs,
            error: isError(node),
            slow: node.span.durationMs >= slowMs,
          })
          if (!collapsed.has(node.span.spanId)) visit(node.children, depth + 1)
        }
      }
      visit(roots, 0)
      return out
    }

    for (let t = 0; t < 2000; t++) {
      const count = 1 + next(18)
      const nodes: NodeView[] = []
      const roots: NodeView[] = []
      const collapsed = new Set<string>()
      for (let i = 0; i < count; i++) {
        const start = 1700000000000000000n + BigInt(next(500)) * 1_000_000n
        const dur = next(300)
        const n: NodeView = {
          ...base,
          span: {
            ...base.span,
            spanId: `t${t}s${i}`,
            startUnixNano: String(start),
            endUnixNano: String(start + BigInt(dur) * 1_000_000n),
            durationMs: dur,
          },
          children: [],
        }
        nodes.push(n)
        if (i === 0 || next(4) === 0) roots.push(n)
        else nodes[next(i)].children.push(n)
        if (next(5) === 0) collapsed.add(n.span.spanId)
      }
      expect(rows(roots, collapsed, 100)).toEqual(refRows(roots, collapsed, 100))
    }
  })
})
