import { TriangleAlert } from 'lucide-react'
import { Fragment } from 'react'
import type { CodeRef, Gap, TraceSummary } from '@/api/types'
import { Badge } from '@/components/ui/badge'
import { statusOf, statusTone } from '@/model/activity'
import { cn } from '@/lib/utils'

/** "Shop.OrderEndpoints.Create" → "OrderEndpoints.Create". */
export const shortFunction = (fn: string) => fn.split('.').slice(-2).join('.')

export function CorrelationBadge({ kind }: { kind: string }) {
  const byTiming = kind === 'heuristic'
  return (
    <Badge
      variant="outline"
      title={byTiming ? 'A request that starts within a second after a click is joined to it' : undefined}
      className="text-muted-foreground"
    >
      {byTiming ? 'linked by timing' : kind}
    </Badge>
  )
}

/** The method a route points to. When a recorded stack trace names it too, it did run. */
export function RoutingChip({ code }: { code: CodeRef }) {
  const ran = code.evidence === 'stack'
  return (
    <Badge
      variant="outline"
      title={ran ? 'The route points to this method, and the stack trace names it: it ran.' : 'The route points to this method.'}
      className={cn('h-4.5 max-w-full px-1.5 font-mono text-[11px]', ran ? 'border-executed/40 text-executed' : 'border-routing/40 bg-routing-soft text-routing')}
    >
      <span className="truncate">route → {code.place ?? shortFunction(code.function)}</span>
    </Badge>
  )
}

/** Text from the collector: `code` between backticks is set as code. */
export function Prose({ text }: { text: string }) {
  return text.split('`').map((part, i) =>
    i % 2 === 1 ? <code key={i} className="font-mono text-[0.95em] break-words text-foreground">{part}</code> : <Fragment key={i}>{part}</Fragment>)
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
      {statusOf(summary) ?? (summary.hasError ? 'error' : '—')}
    </span>
  )
}

const normalGapKinds = new Set(['uncovered-time', 'handler-not-recorded', 'other-origin'])

/** Gaps the user may have to fix (yellow with triangle, also in the tree); the others belong to a healthy request and are only in the details. */
export const isWarningGap = (kind: string) => !normalGapKinds.has(kind)

export function GapNote({ gap }: { gap: Gap }) {
  if (!isWarningGap(gap.kind)) {
    return (
      <p className="text-xs text-muted-foreground">
        <span className="sr-only">Not visible: </span>
        <Prose text={gap.message} />
      </p>
    )
  }
  return (
    <p className="flex gap-1.5 text-xs text-gap">
      <TriangleAlert className="mt-0.5 size-3 shrink-0" aria-hidden />
      <span>
        <span className="sr-only">Not visible: </span>
        <Prose text={gap.message} />
      </span>
    </p>
  )
}

const gapLabels: Record<string, string> = {
  'no-server-span': 'no server span',
  'missing-parent': 'parent not received',
}

/** Compact form for the tree: a short label; the collector's full wording is the tooltip and is read by screen readers. */
export function GapChip({ gap }: { gap: Gap }) {
  return (
    <span title={gap.message} className="inline-flex items-center gap-1 rounded border border-gap/40 px-1.5 text-[11px] text-gap">
      <TriangleAlert className="size-3 shrink-0" aria-hidden />
      <span aria-hidden>{gapLabels[gap.kind] ?? gap.kind}</span>
      <span className="sr-only">{gap.message}</span>
    </span>
  )
}
