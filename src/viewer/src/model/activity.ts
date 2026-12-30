import type { TraceSummary } from '@/api/types'
import { compareNanos } from './time'

export const MAX_TRACES = 500

function newestFirst(a: TraceSummary, b: TraceSummary): number {
  const cmp = compareNanos(b.startUnixNano, a.startUnixNano)
  return cmp !== 0 ? cmp : a.traceId.localeCompare(b.traceId)
}

/** Newest first. A summary for a known trace replaces the older copy: spans of a trace keep arriving. */
export function mergeSummaries(current: TraceSummary[], incoming: TraceSummary[]): TraceSummary[] {
  const byId = new Map<string, TraceSummary>()
  for (let i = 0; i < current.length; i++) byId.set(current[i].traceId, current[i])
  for (let i = 0; i < incoming.length; i++) byId.set(incoming[i].traceId, incoming[i])
  const merged = Array.from(byId.values()).sort(newestFirst)
  return merged.length > MAX_TRACES ? merged.slice(0, MAX_TRACES) : merged
}

/** The collector fills method, route and status from the trace's server span. */
export const hasServer = (s: TraceSummary) => s.method !== null || s.route !== null || s.statusCode !== null

/** A browser's question whether a request to another origin is allowed. A refused one counts: it explains a failed click. */
const isAcceptedPreflight = (s: TraceSummary) => s.method === 'OPTIONS' && s.statusCode !== null && s.statusCode < 400

/** Clocks and timers are not exact; a server entry may begin just after the click's trace seems to end. */
const MOMENT_MS = 50

function sameMoment(click: TraceSummary, entry: TraceSummary): boolean {
  const ms = Number(BigInt(entry.startUnixNano) - BigInt(click.startUnixNano)) / 1_000_000
  return ms >= 0 && ms <= click.durationMs + MOMENT_MS
}

/**
 * Follow mode shows the newest trace that reached a backend. A click whose request went to another origin comes before the
 * server's own entry for that request.
 */
export function followTarget(list: TraceSummary[]): string | null {
  const candidates = list.filter(s => (hasServer(s) || s.otherOrigin) && !isAcceptedPreflight(s))
  const newest = candidates[0]
  if (!newest) return null
  const click = newest.interaction === null ? candidates.find(s => s.otherOrigin && s.interaction !== null && sameMoment(s, newest)) : undefined
  return (click ?? newest).traceId
}

/** What was asked for. The scheme is left out where there is little room. */
export function requestText(s: TraceSummary, short = false): string {
  if (hasServer(s)) return `${s.method ?? ''} ${s.route ?? ''}`.trim()
  if (!s.otherOrigin) return 'no server span'
  const { method, origin, path } = s.otherOrigin
  return `${method ?? ''} ${short ? origin.replace(/^https?:\/\//, '') : origin}${path ?? ''}`.trim()
}

export const statusOf = (s: TraceSummary) => s.statusCode ?? s.otherOrigin?.statusCode ?? null

export function matchesTerm(s: TraceSummary, term: string): boolean {
  if (!term) return true
  return (
    Boolean(s.interaction?.toLowerCase().includes(term)) ||
    Boolean(s.method?.toLowerCase().includes(term)) ||
    Boolean(s.route?.toLowerCase().includes(term)) ||
    Boolean(s.otherOrigin && requestText(s).toLowerCase().includes(term)) ||
    Boolean(statusOf(s)?.toString().includes(term)) ||
    Boolean(s.traceId?.toLowerCase().includes(term))
  )
}

export function statusTone(s: TraceSummary): 'ok' | 'warn' | 'error' | 'unknown' {
  const status = statusOf(s)
  if (s.hasError || (status ?? 0) >= 500) return 'error'
  if (status === null) return 'unknown'
  return status >= 400 ? 'warn' : 'ok'
}
