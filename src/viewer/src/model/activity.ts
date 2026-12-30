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

/** Follow mode shows the newest trace that reached the backend (spec §8). */
export function followTarget(list: TraceSummary[]): string | null {
  return list.find(hasServer)?.traceId ?? null
}

export function matchesTerm(s: TraceSummary, term: string): boolean {
  if (!term) return true
  return (
    Boolean(s.interaction?.toLowerCase().includes(term)) ||
    Boolean(s.method?.toLowerCase().includes(term)) ||
    Boolean(s.route?.toLowerCase().includes(term)) ||
    Boolean(s.statusCode?.toString().includes(term)) ||
    Boolean(s.traceId?.toLowerCase().includes(term))
  )
}

export function statusTone(s: TraceSummary): 'ok' | 'warn' | 'error' | 'unknown' {
  if (s.hasError || (s.statusCode ?? 0) >= 500) return 'error'
  if (s.statusCode === null) return 'unknown'
  return s.statusCode >= 400 ? 'warn' : 'ok'
}
