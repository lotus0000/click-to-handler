import { ChevronRight } from 'lucide-react'
import { memo, useCallback, useMemo, useState, type KeyboardEvent } from 'react'
import type { TraceView } from '@/api/types'
import { ScrollArea } from '@/components/ui/scroll-area'
import { cn } from '@/lib/utils'
import { formatMs } from '@/model/time'
import { displayName, rows, spansWithRecordedMethodBelow, traceBounds, treeSpanName, type Row } from '@/model/tree'
import { CorrelationBadge, GapChip, isWarningGap, KindTag, RoutingChip } from './badges'

// Indentation stops growing here so deep chains keep room for names; the real depth is shown instead.
const MAX_INDENT_LEVELS = 12
const INDENT_PX = 10
const columns = 'grid grid-cols-[minmax(0,1fr)_minmax(68px,17%)_64px] gap-x-2'

export function ExecutionTree({ view, selected, onSelect, slowMs }: {
  view: TraceView
  selected: string | null
  onSelect: (spanId: string) => void
  slowMs: number
}) {
  const [collapsed, setCollapsed] = useState<ReadonlySet<string>>(() => new Set())
  const bounds = useMemo(() => traceBounds(view.roots), [view])
  const withRecordedMethod = useMemo(() => spansWithRecordedMethodBelow(view.roots), [view])
  const total = Math.max(bounds.totalMs, 0.001)
  const list = useMemo(() => rows(view.roots, collapsed, slowMs, bounds.origin), [view, collapsed, slowMs, bounds.origin])
  const toggle = useCallback(
    (spanId: string) =>
      setCollapsed(current => {
        const next = new Set(current)
        if (next.has(spanId)) next.delete(spanId)
        else next.add(spanId)
        return next
      }),
    [],
  )

  return (
    <div className="flex min-h-0 flex-1 flex-col">
      <div className={cn(columns, 'border-b px-3 py-1.5 text-xs text-muted-foreground')}>
        <span>Span</span>
        <span className="flex justify-between font-mono">
          {[0, 0.5, 1].map(f => (
            <span key={f}>{f === 1 ? `${Math.round(total)} ms` : Math.round(total * f)}</span>
          ))}
        </span>
        <span className="text-right">Duration</span>
      </div>
      <ScrollArea className="min-h-0 flex-1">
        <div role="tree" aria-label="Execution tree" className="py-1">
          {list.map(row => (
            <TreeRow
              key={row.node.span.spanId}
              row={row}
              total={total}
              selected={row.node.span.spanId === selected}
              collapsed={collapsed.has(row.node.span.spanId)}
              showRoute={(row.node.code?.evidence === 'routing' || row.node.code?.evidence === 'stack') && !(row.node.kind === 'endpoint' && withRecordedMethod.has(row.node.span.spanId))}
              onToggle={toggle}
              onSelect={onSelect}
            />
          ))}
        </div>
      </ScrollArea>
    </div>
  )
}

const TreeRow = memo(function TreeRow({ row, total, selected, collapsed, showRoute, onToggle, onSelect }: {
  row: Row
  total: number
  selected: boolean
  collapsed: boolean
  showRoute: boolean
  onToggle: (spanId: string) => void
  onSelect: (spanId: string) => void
}) {
  const { node } = row
  const spanId = node.span.spanId
  const problems = node.gaps.filter(gap => isWarningGap(gap.kind))
  const onKeyDown = (event: KeyboardEvent) => {
    if (event.key === 'Enter' || event.key === ' ') {
      event.preventDefault()
      onSelect(spanId)
    }
  }

  return (
    <div
      role="treeitem"
      tabIndex={0}
      data-span-id={spanId}
      aria-level={row.depth + 1}
      aria-selected={selected}
      aria-expanded={row.hasChildren ? !collapsed : undefined}
      onClick={() => onSelect(spanId)}
      onKeyDown={onKeyDown}
      className={cn(columns, 'cth-tree-row cursor-pointer items-start px-3 py-1 text-[13px] outline-none hover:bg-accent/60 focus-visible:bg-accent', selected && 'bg-accent')}
    >
      <div className="min-w-0 overflow-hidden" style={{ paddingLeft: Math.min(row.depth, MAX_INDENT_LEVELS) * INDENT_PX }}>
        <div className="flex min-w-0 items-start gap-1.5">
          {row.hasChildren ? (
            <button
              type="button"
              aria-label={collapsed ? 'Expand' : 'Collapse'}
              onClick={event => {
                event.stopPropagation()
                onToggle(spanId)
              }}
              className="mt-[3px] shrink-0 text-muted-foreground hover:text-foreground"
            >
              <ChevronRight className={cn('size-3.5 transition-transform', !collapsed && 'rotate-90')} />
            </button>
          ) : (
            <span className="w-3.5 shrink-0" />
          )}
          <div className="flex min-w-0 flex-1 flex-wrap items-center gap-x-1.5 gap-y-0.5">
            {row.depth > MAX_INDENT_LEVELS && <span className="shrink-0 font-mono text-[11px] text-muted-foreground">depth {row.depth + 1}</span>}
            <KindTag kind={node.kind} />
            <span className={cn('min-w-0 max-w-full truncate', row.error && 'text-error')} title={node.span.name}>
              {treeSpanName(node.kind, displayName(node), showRoute)}
            </span>
            {showRoute && node.code && <RoutingChip code={node.code} />}
            {node.kind === 'interaction' && node.correlation === 'heuristic' && <CorrelationBadge kind="heuristic" />}
            {row.error && <span className="sr-only">error</span>}
          </div>
        </div>
        {problems.length > 0 && (
          <div className="mt-0.5 flex flex-wrap items-center gap-x-2.5 gap-y-1 pl-5">
            {problems.map(gap => <GapChip key={gap.kind} gap={gap} />)}
          </div>
        )}
      </div>
      <div className="relative mt-1.5 h-2.5" aria-hidden>
        <div
          className={cn('absolute h-full rounded-sm', row.error ? 'bg-error' : row.slow ? 'bg-slow' : 'bg-bar')}
          style={{ left: `${(row.offsetMs / total) * 100}%`, width: `max(2px, ${(row.durationMs / total) * 100}%)` }}
        />
      </div>
      <span className={cn('text-right font-mono text-xs whitespace-nowrap', row.slow ? 'text-slow' : 'text-muted-foreground')}>
        {formatMs(row.durationMs)}
        {row.slow && <span className="sr-only"> (slow)</span>}
      </span>
    </div>
  )
})
