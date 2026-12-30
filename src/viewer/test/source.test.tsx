import { render, screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { resetSessionToken } from '../src/api/client'
import type { NodeView } from '../src/api/types'
import { SourcePanel } from '../src/components/SourcePanel'
import { frameThrown, info, sourceFound, sourceRefused, stubApi, success } from './support'

const all = (nodes: NodeView[]): NodeView[] => nodes.flatMap(n => [n, ...all(n.children)])
const handler = all(success.roots).find(n => n.kind === 'handler')!.code!
const endpoint = all(success.roots).find(n => n.kind === 'endpoint')!.code!
const location = sourceFound.location

describe('source panel', () => {
  beforeEach(() => resetSessionToken())

  it('shows path, evidence line, buttons before code, and puts mapping details in the tooltip', async () => {
    stubApi({ 'api/source?': sourceFound })
    render(<SourcePanel target={{ code: handler }} info={info} dark={false} />)

    const editor = await screen.findByTestId('monaco')
    expect(editor).toHaveAttribute('data-line', String(location.navigationLine))
    expect(editor).toHaveAttribute('data-range', `${location.displayStart}-${location.displayEnd}`)
    expect(editor.textContent).toBe(sourceFound.text)

    const pathEl = screen.getByText(location.relativePath ?? location.file!)
    expect(screen.getByText(`:${location.navigationLine}`)).toBeInTheDocument()
    const evidence = screen.getByText('Executed method')
    expect(evidence.textContent).toBe('Executed method')
    expect(evidence).toHaveAttribute('title', expect.stringContaining('mapped by PDB + Roslyn'))
    if (location.stateMachine) expect(evidence).toHaveAttribute('title', expect.stringContaining('async or iterator'))

    const openBtn = screen.getByRole('button', { name: 'Open in code-server' })
    const copyBtn = screen.getByRole('button', { name: 'Copy path:line' })
    expect(pathEl.compareDocumentPosition(evidence) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy()
    expect(evidence.compareDocumentPosition(openBtn) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy()
    expect(copyBtn.compareDocumentPosition(editor) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy()
  })

  it('routing evidence says the route points here without claiming it ran', async () => {
    stubApi({ 'api/source?': sourceFound })
    render(<SourcePanel target={{ code: endpoint }} info={info} dark={false} />)
    const evidence = await screen.findByText('The route points to this method.')
    expect(evidence.textContent).toBe('The route points to this method.')
    expect(evidence).toHaveAttribute('title', expect.stringContaining('mapped by PDB + Roslyn'))
  })

  it('keeps PDB only visible on the evidence line when declaration mapping was unavailable', async () => {
    stubApi({
      'api/source?': { ...sourceFound, location: { ...location, mapping: 'pdb only', stateMachine: true } },
    })
    render(<SourcePanel target={{ code: handler }} info={info} dark={false} />)
    const evidence = await screen.findByText(/Executed method · PDB only/)
    expect(evidence).toHaveAttribute('title', expect.stringContaining('PDB only'))
    expect(evidence).toHaveAttribute('title', expect.stringContaining('async or iterator'))
  })

  it('Open sends the identity and reports where it opened', async () => {
    const calls = stubApi({
      'api/source?': sourceFound,
      'api/session': { token: 't' },
      'api/open': { message: 'Opened', file: location.file, line: location.navigationLine },
    })
    render(<SourcePanel target={{ code: handler }} info={info} dark={false} />)

    await userEvent.click(await screen.findByRole('button', { name: 'Open in code-server' }))

    expect(await screen.findByRole('status')).toHaveTextContent(`Opened ${location.relativePath ?? location.file}:${location.navigationLine} in code-server`)
    const body = JSON.parse(String(calls.find(c => c.url.endsWith('api/open'))!.init!.body))
    expect(Object.keys(body).sort()).toEqual(['assembly', 'mvid', 'token'])
  })

  it('an editor failure is shown, not swallowed', async () => {
    stubApi({
      'api/source?': sourceFound,
      'api/session': { token: 't' },
      'api/open': () => Response.json({ detail: 'code-server exited with code 1.' }, { status: 502 }),
    })
    render(<SourcePanel target={{ code: handler }} info={info} dark={false} />)

    await userEvent.click(await screen.findByRole('button', { name: 'Open in code-server' }))

    expect(await screen.findByRole('status')).toHaveTextContent('code-server exited with code 1.')
  })

  it('without an editor, Open is disabled and copying is offered', async () => {
    stubApi({ 'api/source?': sourceFound })
    // user-event replaces navigator.clipboard with its own stub during setup; spy on that one.
    const user = userEvent.setup()
    const writeText = vi.spyOn(navigator.clipboard, 'writeText')
    render(<SourcePanel target={{ code: handler }} info={{ ...info, editor: { kind: 'rider', available: false } }} dark={false} />)

    expect(await screen.findByRole('button', { name: 'Open in Rider' })).toBeDisabled()
    expect(screen.getByText(/Rider was not found on this machine/)).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'Copy path:line' }))

    expect(writeText).toHaveBeenCalledWith(`${location.file}:${location.navigationLine}`)
    expect(screen.getByRole('status')).toHaveTextContent(`Copied ${location.file}:${location.navigationLine}`)
  })

  it('auto mode shows the detected editor name on the Open button', async () => {
    stubApi({ 'api/source?': sourceFound })
    const { rerender } = render(<SourcePanel target={{ code: handler }} info={{ ...info, editor: { kind: 'vscode', available: true } }} dark={false} />)

    expect(await screen.findByRole('button', { name: 'Open in VS Code' })).toBeEnabled()

    rerender(<SourcePanel target={{ code: handler }} info={{ ...info, editor: { kind: 'rider', available: true } }} dark={false} />)
    expect(screen.getByRole('button', { name: 'Open in Rider' })).toBeEnabled()

    rerender(<SourcePanel target={{ code: handler }} info={{ ...info, editor: { kind: 'auto', available: false } }} dark={false} />)
    expect(screen.getByRole('button', { name: 'Open in editor' })).toBeDisabled()
    expect(screen.getByText(/No supported editor was found on this machine/)).toBeInTheDocument()
  })

  it('a refused mapping shows the reason and no editor', async () => {
    stubApi({ 'api/source?': sourceRefused })
    render(<SourcePanel target={{ code: handler }} info={info} dark={false} />)

    expect(await screen.findByText(`Source not shown: ${sourceRefused.location.reason}`)).toBeInTheDocument()
    expect(screen.queryByTestId('monaco')).toBeNull()
    expect(screen.queryByRole('button', { name: /Open in/ })).toBeNull()
  })

  it('a stack frame shows its line in the error colour, and Open sends only the numbers of the frame', async () => {
    const calls = stubApi({
      'api/source/frame?': frameThrown,
      'api/session': { token: 't' },
      'api/open/frame': { message: 'Opened', file: frameThrown.location.file, line: 9 },
    })
    const frame = { trace: 't1', span: 's1', exception: 0, frame: 0 }
    render(<SourcePanel target={{ frame, words: 'Thrown here' }} info={info} dark={false} />)

    const editor = await screen.findByTestId('monaco')
    expect(editor).toHaveAttribute('data-line', '9')
    expect(editor).toHaveAttribute('data-error', 'true')
    expect(editor.textContent).toContain('throw new InvalidOperationException')
    expect(screen.getByText('Thrown here')).toBeInTheDocument()
    expect(screen.getByText('app/Stock.cs')).toBeInTheDocument()
    expect(calls[0].url).toMatch(/api\/source\/frame\?trace=t1&span=s1&exception=0&frame=0$/)

    await userEvent.click(screen.getByRole('button', { name: 'Open in code-server' }))

    expect(await screen.findByRole('status')).toHaveTextContent('Opened app/Stock.cs:9 in code-server')
    expect(JSON.parse(String(calls.find(c => c.url.endsWith('api/open/frame'))!.init!.body))).toEqual(frame)
  })

  it('a failed request is reported', async () => {
    stubApi({ 'api/source?': () => Response.json({ detail: 'boom' }, { status: 500 }) })
    render(<SourcePanel target={{ code: handler }} info={info} dark={false} />)
    expect(await screen.findByText('Could not load source: boom')).toBeInTheDocument()
  })
})
