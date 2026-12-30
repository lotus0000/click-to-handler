import { TriangleAlert } from 'lucide-react'
import type { Gap, TraceSummary } from '@/api/types'
import { Badge } from '@/components/ui/badge'
import { statusTone } from '@/model/activity'
import { formatMs } from '@/model/time'
import { cn } from '@/lib/utils'

/** "Shop.OrderEndpoints.Create" → "OrderEndpoints.Create". */
export const shortFunction = (fn: string) => fn.split('.').slice(-2).join('.')

export function CorrelationBadge({ kind }: { kind: string }) {
  return kind === 'heuristic' ? (
    <Badge variant="outline" title="Linked by timing, not proven" className="border-dashed border-heuristic text-heuristic">
      heuristic
    </Badge>
  ) : (
    <Badge variant="outline" className="text-muted-foreground">
      {kind}
    </Badge>
  )
}

export function RoutingChip({ fn }: { fn: string }) {
  return (
    <Badge
      variant="outline"
      title="Routing metadata: the route points here; whether it ran is not recorded"
      className="h-4.5 max-w-full border-routing/40 bg-routing-soft px-1.5 font-mono text-[11px] text-routing"
    >
      <span className="truncate">route → {shortFunction(fn)}</span>
    </Badge>
  )
}

export function KindTag({ kind }: { kind: string }) {
  return <span className="shrink-0 font-mono text-[11px] text-muted-foreground">{kind}</span>
}

export function StatusText({ summary }: { summary: TraceSummary }) {
  const tone = statusTone(summary)
  return (
    <span
      className={cn(
        'font-mono text-xs',
        tone === 'error' && 'text-error',
        tone === 'warn' && 'text-heuristic',
        tone === 'ok' && 'text-success',
        tone === 'unknown' && 'text-muted-foreground',
      )}
    >
      {summary.statusCode ?? (summary.hasError ? 'error' : '—')}
    </span>
  )
}

const normalGapKinds = new Set(['uncovered-time', 'handler-not-recorded'])

/** Gaps the user may have to fix (yellow with triangle); uncovered-time and handler-not-recorded are normal. */
export const isWarningGap = (kind: string) => !normalGapKinds.has(kind)

/** In the tree, uncovered-time is shown only when it is at least 20% of the whole trace; other gaps always show. */
export function gapShownInTree(gap: Gap, totalMs: number): boolean {
  if (gap.kind !== 'uncovered-time') return true
  return gap.ms != null && totalMs > 0 && gap.ms * 5 >= totalMs
}

export function GapNote({ gap }: { gap: Gap }) {
  if (!isWarningGap(gap.kind)) {
    return (
      <p className="text-xs text-muted-foreground">
        <span className="sr-only">Not visible: </span>
        {gap.message}
      </p>
    )
  }
  return (
    <p className="flex gap-1.5 text-xs text-gap">
      <TriangleAlert className="mt-0.5 size-3 shrink-0" aria-hidden />
      <span>
        <span className="sr-only">Not visible: </span>
        {gap.message}
      </span>
    </p>
  )
}

const gapLabels: Record<string, string> = {
  'uncovered-time': 'time not covered',
  'no-server-span': 'no server span',
  'missing-parent': 'parent not received',
  'handler-not-recorded': 'handler not recorded',
}

/** Compact form for the tree: a short label; the collector's full wording is the tooltip and is read by screen readers. */
export function GapChip({ gap }: { gap: Gap }) {
  const label = gap.kind === 'uncovered-time' && gap.ms != null
    ? `${formatMs(gap.ms)} not recorded`
    : (gapLabels[gap.kind] ?? gap.kind)
  if (!isWarningGap(gap.kind)) {
    return (
      <span title={gap.message} className="inline-flex items-center text-[11px] text-muted-foreground">
        <span aria-hidden>{label}</span>
        <span className="sr-only">{gap.message}</span>
      </span>
    )
  }
  return (
    <span title={gap.message} className="inline-flex items-center gap-1 rounded border border-gap/40 px-1.5 text-[11px] text-gap">
      <TriangleAlert className="size-3 shrink-0" aria-hidden />
      <span aria-hidden>{label}</span>
      <span className="sr-only">{gap.message}</span>
    </span>
  )
}
