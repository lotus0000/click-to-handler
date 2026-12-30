import type { CodeRef, NodeView } from '@/api/types'
import { compareNanos, offsetMs } from './time'

export interface Row {
  node: NodeView
  depth: number
  hasChildren: boolean
  offsetMs: number
  durationMs: number
  error: boolean
  slow: boolean
}

export interface TreeIndex {
  byId: Map<string, NodeView>
  parentById: Map<string, NodeView>
}

const byStart = (a: NodeView, b: NodeView) => compareNanos(a.span.startUnixNano, b.span.startUnixNano)

function sortedByStart(nodes: NodeView[]): NodeView[] {
  if (nodes.length <= 1) return nodes
  for (let i = 1; i < nodes.length; i++) {
    if (compareNanos(nodes[i - 1].span.startUnixNano, nodes[i].span.startUnixNano) > 0) {
      return [...nodes].sort(byStart)
    }
  }
  return nodes
}

/** Pre-order iterative walk (safe on deep chains). Return false from visit to stop early. */
function walkTree(roots: NodeView[], visit: (node: NodeView, parent: NodeView | undefined) => boolean | void): void {
  const nodes: NodeView[] = []
  const parents: Array<NodeView | undefined> = []
  for (let i = roots.length - 1; i >= 0; i--) {
    nodes.push(roots[i])
    parents.push(undefined)
  }
  while (nodes.length > 0) {
    const node = nodes.pop()!
    const parent = parents.pop()
    if (visit(node, parent) === false) return
    const children = node.children
    for (let i = children.length - 1; i >= 0; i--) {
      nodes.push(children[i])
      parents.push(node)
    }
  }
}

export function traceBounds(roots: NodeView[]): { origin: bigint; totalMs: number } {
  let minStart: string | undefined
  let maxEnd: string | undefined
  walkTree(roots, node => {
    const start = node.span.startUnixNano
    const end = node.span.endUnixNano
    if (minStart === undefined || compareNanos(start, minStart) < 0) minStart = start
    if (maxEnd === undefined || compareNanos(end, maxEnd) > 0) maxEnd = end
  })
  if (minStart === undefined) return { origin: 0n, totalMs: 0 }
  const origin = BigInt(minStart)
  const end = BigInt(maxEnd!)
  return { origin, totalMs: end > origin ? Number(end - origin) / 1_000_000 : 0 }
}

export function isError(node: NodeView): boolean {
  const status = Number(node.span.attributes['http.response.status_code'] ?? 0)
  return node.span.status === 'error' || status >= 500
}

/** Pre-order rows, iterative (safe on 5,000-deep chains), children in start order; collapsed nodes hide descendants. */
export function rows(roots: NodeView[], collapsed: ReadonlySet<string>, slowMs: number, origin?: bigint): Row[] {
  const base = origin ?? traceBounds(roots).origin
  const result: Row[] = []
  const nodeStack: NodeView[] = []
  const depthStack: number[] = []
  const orderedRoots = sortedByStart(roots)
  for (let i = orderedRoots.length - 1; i >= 0; i--) {
    nodeStack.push(orderedRoots[i])
    depthStack.push(0)
  }
  while (nodeStack.length > 0) {
    const node = nodeStack.pop()!
    const depth = depthStack.pop()!
    const children = node.children
    result.push({
      node,
      depth,
      hasChildren: children.length > 0,
      offsetMs: offsetMs(node.span.startUnixNano, base),
      durationMs: node.span.durationMs,
      error: isError(node),
      slow: node.span.durationMs >= slowMs,
    })
    if (children.length > 0 && !collapsed.has(node.span.spanId)) {
      const ordered = sortedByStart(children)
      const nextDepth = depth + 1
      for (let i = ordered.length - 1; i >= 0; i--) {
        nodeStack.push(ordered[i])
        depthStack.push(nextDepth)
      }
    }
  }
  return result
}

export function indexTree(roots: NodeView[]): TreeIndex {
  const byId = new Map<string, NodeView>()
  const parentById = new Map<string, NodeView>()
  walkTree(roots, (node, parent) => {
    byId.set(node.span.spanId, node)
    if (parent) parentById.set(node.span.spanId, parent)
  })
  return { byId, parentById }
}

export function findNode(roots: NodeView[], spanId: string): NodeView | undefined {
  let found: NodeView | undefined
  walkTree(roots, node => {
    if (node.span.spanId === spanId) {
      found = node
      return false
    }
  })
  return found
}

/** Span IDs that have a recorded handler or action span anywhere below them. Iterative O(N) for the whole tree. */
export function spansWithRecordedMethodBelow(roots: NodeView[]): Set<string> {
  const nodes: NodeView[] = []
  const parents: number[] = []
  const nodeStack: NodeView[] = []
  const parentStack: number[] = []
  for (let i = roots.length - 1; i >= 0; i--) {
    nodeStack.push(roots[i])
    parentStack.push(-1)
  }
  while (nodeStack.length > 0) {
    const node = nodeStack.pop()!
    const parentIdx = parentStack.pop()!
    const idx = nodes.length
    nodes.push(node)
    parents.push(parentIdx)
    const children = node.children
    for (let i = children.length - 1; i >= 0; i--) {
      nodeStack.push(children[i])
      parentStack.push(idx)
    }
  }
  const hasBelow = new Uint8Array(nodes.length)
  const result = new Set<string>()
  for (let i = nodes.length - 1; i >= 0; i--) {
    if (hasBelow[i]) result.add(nodes[i].span.spanId)
    const p = parents[i]
    if (p >= 0 && (hasBelow[i] || nodes[i].kind === 'handler' || nodes[i].kind === 'action')) {
      hasBelow[p] = 1
    }
  }
  return result
}

const INLINE_LAMBDA = 'Program (lambda)'

/** The span's name; an inline endpoint, which has no name of its own, is named by its place ("Program.cs:30"). */
export const displayName = (node: NodeView) =>
  node.code?.place ? node.span.name.replace(INLINE_LAMBDA, node.code.place) : node.span.name

/** The method's full name, or its place when it has none. */
export const methodName = (code: CodeRef) => code.place ?? code.function

/** "Shop.OrderEndpoints.Create" → "OrderEndpoints.Create". */
export const shortFunction = (fn: string) => fn.split('.').slice(-2).join('.')

/** The display name MVC gives a controller action by itself: "Shop.OrdersController.Create (Shop)". Any other name is the app's own. */
const mvcDisplayName = (code: CodeRef) => `${code.function} (${code.assembly.split(/[\\/]/).at(-1)!.replace(/\.dll$/i, '')})`

/**
 * Name shown in a tree row: drops a leading prefix that only repeats the kind tag already in front of it.
 * The tooltip and inspector keep the recorded span name unchanged.
 */
export function treeSpanName(kind: string, name: string, hasRouteChip = false, code: CodeRef | null = null): string {
  let stripped = name
  if (kind === 'interaction' && name.startsWith('interaction: ')) {
    stripped = name.slice('interaction: '.length)
  } else if (kind === 'endpoint' && name.startsWith('endpoint ')) {
    stripped = name.slice('endpoint '.length)
    if (stripped.startsWith('HTTP: ')) stripped = stripped.slice('HTTP: '.length)
    if (code && stripped === mvcDisplayName(code)) stripped = shortFunction(code.function)
  } else if (kind === 'handler' && name.startsWith('handler ')) {
    stripped = name.slice('handler '.length)
  } else if (kind === 'action' && name.startsWith('action ')) {
    stripped = name.slice('action '.length)
  }
  if (kind === 'endpoint' && hasRouteChip) {
    const arrow = stripped.indexOf(' => ')
    if (arrow > 0) stripped = stripped.slice(0, arrow)
  }
  return stripped.length > 0 ? stripped : name
}

/** The first executed method if there is one (what the developer usually wants), else the first routing method, else the first server span, else a request to another origin (it says where to look), else the first root. */
export function defaultSelection(roots: NodeView[]): string | undefined {
  let executed: string | undefined
  let routing: string | undefined
  let firstServer: string | undefined
  let otherOrigin: string | undefined
  walkTree(roots, node => {
    if (node.code?.evidence === 'executed') {
      executed = node.span.spanId
      return false
    }
    if (routing === undefined && node.code) routing = node.span.spanId
    if (otherOrigin === undefined && node.gaps.some(g => g.kind === 'other-origin')) otherOrigin = node.span.spanId
    if (firstServer === undefined && node.kind === 'server') firstServer = node.span.spanId
  })
  return executed ?? routing ?? firstServer ?? otherOrigin ?? roots[0]?.span.spanId
}
