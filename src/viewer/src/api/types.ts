// The collector's JSON (src/ClickToHandler.Collector/Analysis/TraceViews.cs, Store/SpanRecord.cs, Source/PdbSourceMap.cs).
// Nanosecond times are strings: they exceed JavaScript's exact integer range.

export type Attributes = Record<string, unknown>

export interface SpanEvent {
  name: string
  timeUnixNano: string
  attributes: Attributes
}

export interface SpanRecord {
  traceId: string
  spanId: string
  parentSpanId: string | null
  name: string
  kind: string
  service: string
  scope: string
  startUnixNano: string
  endUnixNano: string
  status: string
  statusMessage: string | null
  attributes: Attributes
  events: SpanEvent[]
  resource: Attributes
  durationMs: number
}

/**
 * A method identity. `evidence` is "executed" (a span of that method ran), "stack" (the route points to it and a recorded
 * stack trace names it) or "routing" (route metadata only). `place` ("Program.cs:30") names an inline endpoint.
 */
export interface CodeRef {
  assembly: string
  mvid: string
  token: number
  function: string
  evidence: string
  place: string | null
}

/** One of the app's own stack frames. `thrown`: no other frame lies between it and the throw. `inMethod`: it lies in the method of its step. */
export interface FrameView {
  function: string
  path: string
  line: number
  thrown: boolean
  inMethod: boolean
}

export interface ExceptionView {
  frames: FrameView[]
}

/** Names a recorded frame by its numbers; the collector takes the path from its own record. */
export interface FrameRef {
  trace: string
  span: string
  exception: number
  frame: number
}

export interface Gap {
  kind: string
  message: string
  ms?: number | null
}

export interface NodeView {
  span: SpanRecord
  kind: string
  evidence: string
  correlation: string | null
  code: CodeRef | null
  gaps: Gap[]
  children: NodeView[]
  /** One entry for each "exception" event of the span, in the same order. */
  exceptions: ExceptionView[]
}

/** A request from the page to another origin on this computer: its server steps are in a trace of their own. */
export interface OtherOriginRequest {
  origin: string
  method: string | null
  path: string | null
  statusCode: number | null
}

export interface TraceSummary {
  traceId: string
  startUnixNano: string
  durationMs: number
  interaction: string | null
  correlation: string | null
  method: string | null
  route: string | null
  statusCode: number | null
  hasError: boolean
  spanCount: number
  sampling: string
  otherOrigin: OtherOriginRequest | null
}

export interface ExplainLine {
  kind: string
  text: string
  spanIds: string[]
}

export interface TraceView {
  summary: TraceSummary
  roots: NodeView[]
  truncated: boolean
  explanation: ExplainLine[]
}

export interface SourceLocation {
  found: boolean
  reason: string | null
  file: string | null
  relativePath: string | null
  displayStart: number
  displayEnd: number
  navigationLine: number
  executableLines: number[]
  kind: string | null
  stateMachine: boolean
  mapping: string | null
}

export interface SourceResponse {
  location: SourceLocation
  text: string | null
}

export interface CollectorInfo {
  version: string
  sourceRoots: string[]
  editor: { kind: string; available: boolean }
}

export interface OpenResult {
  message: string
  file: string
  line: number
}
