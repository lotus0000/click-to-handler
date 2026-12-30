import { Fragment, useMemo, useState, type ReactNode } from 'react'
import type { CollectorInfo, FrameView, NodeView, SpanEvent, TraceView } from '@/api/types'
import { Badge } from '@/components/ui/badge'
import { cn } from '@/lib/utils'
import { clock, formatMs } from '@/model/time'
import { displayName, indexTree, isError, methodName } from '@/model/tree'
import { CorrelationBadge, GapNote, KindTag, RoutingChip, shortFunction } from './badges'
import { SourcePanel, type SourceTarget } from './SourcePanel'

/** A line of a stack trace, by its numbers; "method" is the step's own method. */
type Place = { exception: number; frame: number } | 'method'

function wordsFor(frame: FrameView, index: number): string {
  if (frame.thrown) return 'Thrown here'
  // The method that threw is not the app's: a guard such as ArgumentNullException.ThrowIfNull, or a library.
  return index === 0 ? 'Thrown in a call from this line' : 'Called from here'
}

export function Inspector({ view, spanId, info, dark, onSelect }: {
  view: TraceView | null
  spanId: string | null
  info: CollectorInfo | null
  dark: boolean
  onSelect: (spanId: string) => void
}) {
  const index = useMemo(() => (view ? indexTree(view.roots) : null), [view])
  const node = index && spanId ? index.byId.get(spanId) : undefined
  const [chosen, setChosen] = useState<{ spanId: string; place: Place } | null>(null)
  if (!view || !index || !node) {
    return (
      <aside aria-label="Inspector" className="p-6 text-sm text-muted-foreground">
        Select a span to see what it recorded.
      </aside>
    )
  }
  const span = node.span
  const parent = span.parentSpanId ? index.byId.get(span.parentSpanId) : undefined
  // Only a method that is recorded as executed is named as where this span ran.
  let owner: NodeView | undefined
  for (let cur = index.parentById.get(span.spanId); cur; cur = index.parentById.get(cur.span.spanId)) {
    if (cur.code?.evidence === 'executed') {
      owner = cur
      break
    }
  }

  const exceptions = span.events.filter(e => e.name === 'exception')
  const firstWithFrames = node.exceptions.findIndex(e => e.frames.length > 0)
  const place: Place = chosen?.spanId === span.spanId ? chosen.place : firstWithFrames >= 0 ? { exception: firstWithFrames, frame: 0 } : 'method'
  const frame = place === 'method' ? undefined : node.exceptions[place.exception]?.frames[place.frame]
  const target: SourceTarget | null = place !== 'method' && frame
    ? { frame: { trace: span.traceId, span: span.spanId, ...place }, words: wordsFor(frame, place.frame) }
    : node.code ? { code: node.code } : null
  const otherOrigin = node.gaps.find(g => g.kind === 'other-origin')
  const gaps = node.gaps.filter(g => g !== otherOrigin)

  return (
    <aside aria-label="Inspector" className="flex min-h-0 min-w-0 flex-1 flex-col">
      {/* A plain vertical scroller: content must never grow wider than the pane (Monaco measures its container). */}
      <div className="min-h-0 min-w-0 flex-1 overflow-x-hidden overflow-y-auto">
        <div className="space-y-4 px-3 py-4">
          <div className="space-y-1.5">
            <div className="flex flex-wrap items-center gap-1.5">
              <KindTag kind={node.kind} />
              {node.code?.evidence !== 'routing' && <Badge variant="outline" className="border-executed/40 text-executed">executed</Badge>}
              {(node.code?.evidence === 'routing' || node.code?.evidence === 'stack') && <RoutingChip code={node.code} />}
              {node.correlation && (node.kind === 'interaction' || node.correlation !== 'heuristic') && <CorrelationBadge kind={node.correlation} />}
              {isError(node) && <Badge variant="outline" className="border-error/40 text-error">error</Badge>}
            </div>
            <h2 className="break-words font-mono text-sm font-medium">
              {/* A routing-only identity names where the route points, not code that ran: it stays in the chip. */}
              {node.code?.evidence === 'executed' ? methodName(node.code) : displayName(node)}
            </h2>
            {node.code?.evidence === 'stack' && <p className="text-xs text-muted-foreground">Ran: the stack trace names it.</p>}
          </div>

          {exceptions.map((event, i) => (
            <ExceptionBlock
              key={i}
              event={event}
              frames={node.exceptions[i]?.frames ?? []}
              method={node.code ? methodName(node.code) : null}
              selected={place === 'method' ? 'method' : place.exception === i ? place.frame : null}
              onSelect={frame => setChosen({ spanId: span.spanId, place: frame === 'method' ? 'method' : { exception: i, frame } })}
            />
          ))}

          <section aria-label="Source">
            {target ? <SourcePanel target={target} info={info} dark={dark} />
              : otherOrigin ? <GapNote gap={otherOrigin} />
              : <NoSource node={node} owner={owner} onSelect={onSelect} />}
          </section>

          <dl className="grid grid-cols-[96px_minmax(0,1fr)] gap-x-3 gap-y-1.5 text-xs">
            <Fact label="Duration">{formatMs(span.durationMs)}</Fact>
            <Fact label="Start → end">{clock(span.startUnixNano, true)} → {clock(span.endUnixNano, true)}</Fact>
            <Fact label="Trace" mono>{span.traceId}</Fact>
            <Fact label="Span" mono>{span.spanId}</Fact>
            <Fact label="Parent" mono>
              {!span.parentSpanId ? (
                'root'
              ) : parent ? (
                <button type="button" className="underline underline-offset-2" onClick={() => onSelect(parent.span.spanId)}>
                  {span.parentSpanId}
                </button>
              ) : (
                `${span.parentSpanId} (not received)`
              )}
            </Fact>
            <Fact label="Service">{`${span.service} · ${span.scope}`}</Fact>
            <Fact label="Status">{span.statusMessage ? `${span.status}: ${span.statusMessage}` : span.status}</Fact>
          </dl>

          {gaps.length > 0 && (
            <section aria-label="Visibility" className="space-y-1">
              {gaps.map(gap => <GapNote key={gap.kind} gap={gap} />)}
            </section>
          )}

          <Attributes attributes={span.attributes} />
        </div>
      </div>
    </aside>
  )
}

function Fact({ label, mono, children }: { label: string; mono?: boolean; children: ReactNode }) {
  return (
    <>
      <dt className="text-muted-foreground">{label}</dt>
      <dd className={cn('break-all', mono && 'font-mono')}>{children}</dd>
    </>
  )
}


function NoSource({ node, owner, onSelect }: { node: NodeView; owner: NodeView | undefined; onSelect: (spanId: string) => void }) {
  return (
    <div className="space-y-2 text-xs text-muted-foreground">
      <p>
        {node.kind === 'database'
          ? 'A database operation has no method identity, so there is no source to show.'
          : 'This span has no method identity, so there is no source to show.'}
        {owner && (
          <>
            {' It ran inside '}
            <button type="button" className="font-mono text-foreground underline underline-offset-2" onClick={() => onSelect(owner.span.spanId)}>
              {methodName(owner.code!)}
            </button>
            ; select it to see its code.
          </>
        )}
      </p>
      {node.kind === 'database' && <p>SQL text, parameters and connection details are never exported.</p>}
    </div>
  )
}

function ExceptionBlock({ event, frames, method, selected, onSelect }: {
  event: SpanEvent
  frames: FrameView[]
  /** The step's own method: reachable from here also when no frame lies in it. */
  method: string | null
  selected: number | 'method' | null
  onSelect: (frame: number | 'method') => void
}) {
  const a = event.attributes
  const stack = a['exception.stacktrace']
  const raw = 'overflow-auto whitespace-pre-wrap font-mono text-[11px] leading-[14px] text-muted-foreground'
  return (
    <section aria-label="Exception" className="space-y-1.5 rounded-md border border-error/40 bg-error-soft p-2.5">
      <p className="font-mono text-xs font-medium leading-tight text-error">{String(a['exception.type'] ?? 'Exception')}</p>
      {a['exception.message'] != null && <p className="text-sm leading-snug">{String(a['exception.message'])}</p>}
      {frames.length > 0 && (
        <ul aria-label="Stack frames" className="space-y-0.5">
          {frames.map((frame, i) => (
            <li key={i}>
              <FrameButton pressed={selected === i} onClick={() => onSelect(i)} name={frame.function} place={`${frame.path}:${frame.line}`} />
            </li>
          ))}
          {method !== null && !frames.some(f => f.inMethod) && (
            <li>
              <FrameButton pressed={selected === 'method'} onClick={() => onSelect('method')} name={shortFunction(method)} place="the method of this step" />
            </li>
          )}
        </ul>
      )}
      {stack != null && (frames.length > 0 ? (
        <details>
          <summary className="cursor-pointer text-[11px] text-muted-foreground">Full stack trace</summary>
          <pre className={cn(raw, 'mt-1 max-h-60')}>{String(stack)}</pre>
        </details>
      ) : (
        <>
          <pre className={cn(raw, 'max-h-[4.5rem]')}>{String(stack)}</pre>
          <p className="text-[11px] leading-snug text-muted-foreground">Methods without a span of their own appear only as frames in this recorded stack trace.</p>
        </>
      ))}
    </section>
  )
}

function FrameButton({ pressed, onClick, name, place }: { pressed: boolean; onClick: () => void; name: string; place: string }) {
  return (
    <button
      type="button"
      aria-pressed={pressed}
      onClick={onClick}
      className={cn(
        'flex w-full flex-wrap gap-x-2 rounded border border-transparent px-1.5 py-0.5 text-left font-mono text-[11px] hover:bg-background/60',
        pressed && 'border-error/40 bg-background',
      )}
    >
      {name && <span className="break-all">{name}</span>}
      <span className={cn('break-all', name && 'text-muted-foreground')}>{place}</span>
    </button>
  )
}

function Attributes({ attributes }: { attributes: Record<string, unknown> }) {
  const entries = Object.entries(attributes).sort(([a], [b]) => a.localeCompare(b))
  if (entries.length === 0) return null
  return (
    <section aria-label="Attributes">
      <h3 className="mb-1.5 text-xs font-medium text-muted-foreground">Attributes</h3>
      <dl className="grid grid-cols-[minmax(0,42%)_minmax(0,1fr)] gap-x-3 gap-y-1 font-mono text-[11px]">
        {entries.map(([key, value]) => (
          <Fragment key={key}>
            <dt className="truncate text-muted-foreground" title={key}>{key}</dt>
            <dd className="break-all">{typeof value === 'string' ? value : JSON.stringify(value)}</dd>
          </Fragment>
        ))}
      </dl>
    </section>
  )
}
