import { Copy, ExternalLink } from 'lucide-react'
import { lazy, Suspense, useEffect, useState } from 'react'
import { getFrameSource, getSource, openFrameInEditor, openInEditor } from '@/api/client'
import type { CodeRef, CollectorInfo, FrameRef, SourceLocation, SourceResponse } from '@/api/types'
import { Button } from '@/components/ui/button'
import { cn } from '@/lib/utils'

// Monaco is large: it loads only when a source panel is shown.
const MonacoView = lazy(() => import('./MonacoView'))

export function editorName(kind?: string): string {
  if (kind === 'vscode') return 'VS Code'
  if (kind === 'rider') return 'Rider'
  if (!kind || kind === 'auto' || kind === 'none') return 'editor'
  return kind
}

export function describeSource(code: CodeRef, location: SourceLocation): string {
  const evidence = code.evidence === 'routing' ? 'The route points to this method.'
    : 'Executed method'
  return location.mapping === 'pdb only' ? `${evidence} · PDB only (declaration not found)` : evidence
}

export function describeMapping(location: SourceLocation): string {
  const mapping = location.mapping === 'pdb only' ? 'mapped by PDB only (declaration not found)' : 'mapped by PDB + Roslyn'
  return [mapping, location.kind, location.stateMachine ? 'async or iterator' : null].filter(Boolean).join(' · ')
}

/** A method, or a line of a recorded stack trace with the words for it ("Thrown here"). */
export type SourceTarget = { code: CodeRef } | { frame: FrameRef; words: string }

type State = { status: 'loading' } | { status: 'loaded'; source: SourceResponse } | { status: 'failed'; message: string }
type Notice = { tone: 'ok' | 'error'; text: string }

export function SourcePanel({ target, info, dark }: { target: SourceTarget; info: CollectorInfo | null; dark: boolean }) {
  const [state, setState] = useState<State>({ status: 'loading' })
  const [notice, setNotice] = useState<Notice | null>(null)
  const identity = 'code' in target
    ? `${target.code.assembly}|${target.code.mvid}|${target.code.token}`
    : `${target.frame.trace}|${target.frame.span}|${target.frame.exception}|${target.frame.frame}`

  useEffect(() => {
    let current = true
    setState({ status: 'loading' })
    setNotice(null)
    ;('code' in target ? getSource(target.code) : getFrameSource(target.frame)).then(
      source => current && setState({ status: 'loaded', source }),
      (e: Error) => current && setState({ status: 'failed', message: e.message }),
    )
    return () => {
      current = false
    }
    // Refetch only when the identity changes, not when an equal object arrives with a refreshed trace.
  }, [identity]) // eslint-disable-line react-hooks/exhaustive-deps

  if (state.status === 'loading') return <p className="text-xs text-muted-foreground">Loading source…</p>
  if (state.status === 'failed') return <p className="text-xs text-error">Could not load source: {state.message}</p>

  const { location, text } = state.source
  if (!location.found || text === null) {
    return <p className="text-xs text-gap">Source not shown: {location.reason ?? 'the collector gave no reason.'}</p>
  }

  const shownPath = location.relativePath ?? location.file!
  const pathAndLine = `${location.file}:${location.navigationLine}`
  const editor = editorName(info?.editor.kind)
  const available = info?.editor.available ?? false
  const namedEditor = Boolean(info?.editor.kind && info.editor.kind !== 'auto' && info.editor.kind !== 'none')
  const missingTitle = namedEditor
    ? `${editor} was not found; copy the path instead.`
    : 'No supported editor was found; copy the path instead.'
  const missingNote = namedEditor
    ? `${editor} was not found on this machine; use “Copy path:line”.`
    : 'No supported editor was found on this machine; use “Copy path:line”.'

  const open = async () => {
    setNotice(null)
    try {
      const result = await ('code' in target ? openInEditor(target.code) : openFrameInEditor(target.frame))
      setNotice({ tone: 'ok', text: `Opened ${shownPath}:${result.line} in ${editor}` })
    } catch (e) {
      setNotice({ tone: 'error', text: (e as Error).message })
    }
  }
  const copy = async () => {
    try {
      await navigator.clipboard.writeText(pathAndLine)
      setNotice({ tone: 'ok', text: `Copied ${pathAndLine}` })
    } catch {
      setNotice({ tone: 'error', text: `Copy failed. Path: ${pathAndLine}` })
    }
  }

  return (
    <div className="space-y-2">
      <div className="space-y-0.5">
        <p className="break-all font-mono text-xs">
          <span>{shownPath}</span>
          <span className="whitespace-nowrap text-muted-foreground">:{location.navigationLine}</span>
        </p>
        {'code' in target ? (
          <p className="text-xs text-muted-foreground" title={describeMapping(location)}>
            {describeSource(target.code, location)}
          </p>
        ) : (
          <p className="text-xs text-error">{target.words}</p>
        )}
      </div>
      <div className="flex flex-wrap gap-2">
        <Button size="sm" onClick={open} disabled={!available} title={available ? undefined : missingTitle}>
          <ExternalLink />
          Open in {editor}
        </Button>
        <Button size="sm" variant="outline" onClick={copy}>
          <Copy />
          Copy path:line
        </Button>
      </div>
      {info && !available && <p className="text-xs text-muted-foreground">{missingNote}</p>}
      {notice && (
        <p role="status" className={cn('text-xs', notice.tone === 'error' ? 'text-error' : 'text-success')}>
          {notice.text}
        </p>
      )}
      <div className="h-80 overflow-hidden rounded-md border">
        <Suspense fallback={<p className="p-3 text-xs text-muted-foreground">Loading editor…</p>}>
          <MonacoView
            text={text}
            displayStart={location.displayStart}
            displayEnd={location.displayEnd}
            navigationLine={location.navigationLine}
            executableLines={location.executableLines}
            dark={dark}
            error={'frame' in target}
            language={/\.cs$/i.test(shownPath) ? 'csharp' : 'plaintext'}
          />
        </Suspense>
      </div>
    </div>
  )
}
