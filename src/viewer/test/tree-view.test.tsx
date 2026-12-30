import { render, screen, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'
import type { NodeView, TraceView } from '../src/api/types'
import { ExecutionTree } from '../src/components/ExecutionTree'
import { failure, heuristic, success } from './support'

const items = () => screen.getAllByRole('treeitem')

describe('execution tree', () => {
  it('shows one row per span, with kinds, and routing as a chip only when no handler or action ran below', () => {
    const { unmount } = render(<ExecutionTree view={success} selected={null} onSelect={() => {}} slowMs={200} />)

    expect(items()).toHaveLength(8)
    const endpoint = items()[3]
    expect(within(endpoint).getByText('endpoint')).toBeInTheDocument()
    expect(within(endpoint).queryByText('route → Orders.LoadAsync')).toBeNull()
    unmount()

    render(<ExecutionTree view={heuristic} selected={null} onSelect={() => {}} slowMs={200} />)
    const heuristicEndpoint = items().find(i => within(i).queryByText('endpoint'))!
    expect(within(heuristicEndpoint).getByText('route → Orders.LoadAsync')).toBeInTheDocument()
  })

  it('hides the endpoint route chip when an action is nested below the endpoint', () => {
    const heuristicEndpoint = heuristic.roots[0].children[0].children[0].children[0]
    const withAction: TraceView = {
      ...heuristic,
      roots: [{
        ...heuristic.roots[0],
        children: [{
          ...heuristic.roots[0].children[0],
          children: [{
            ...heuristic.roots[0].children[0].children[0],
            children: [{
              ...heuristicEndpoint,
              children: [{
                ...heuristicEndpoint.children[0],
                kind: 'internal',
                span: { ...heuristicEndpoint.children[0].span, spanId: 'mid-1', name: 'filter' },
                children: [{
                  ...heuristicEndpoint.children[0],
                  kind: 'action',
                  span: { ...heuristicEndpoint.children[0].span, spanId: 'act-2', name: 'action OrdersController.List' },
                  children: [],
                }],
              }],
            }],
          }],
        }],
      }],
    }

    render(<ExecutionTree view={withAction} selected={null} onSelect={() => {}} slowMs={200} />)
    const endpointRow = items().find(i => within(i).queryByText('endpoint'))!
    expect(within(endpointRow).queryByText('route → Orders.LoadAsync')).toBeNull()
  })

  it('collapses and expands', async () => {
    render(<ExecutionTree view={success} selected={null} onSelect={() => {}} slowMs={200} />)
    const handler = items()[4]

    await userEvent.click(within(handler).getByRole('button', { name: 'Collapse' }))
    expect(items()).toHaveLength(5)
    expect(handler).toHaveAttribute('aria-expanded', 'false')

    await userEvent.click(within(items()[4]).getByRole('button', { name: 'Expand' }))
    expect(items()).toHaveLength(8)
  })

  it('selects with click and keyboard', async () => {
    const onSelect = vi.fn()
    render(<ExecutionTree view={success} selected={null} onSelect={onSelect} slowMs={200} />)

    await userEvent.click(items()[5])
    items()[6].focus()
    await userEvent.keyboard('{Enter}')

    expect(onSelect.mock.calls.map(c => c[0])).toEqual([items()[5].dataset.spanId, items()[6].dataset.spanId])
  })

  it('shows heuristic links and important gaps with full wording', () => {
    render(<ExecutionTree view={heuristic} selected={null} onSelect={() => {}} slowMs={200} />)

    const all = (nodes: NodeView[]): NodeView[] => nodes.flatMap(n => [n, ...all(n.children)])
    const gaps = all(heuristic.roots).flatMap(n => n.gaps)
    expect(gaps.map(g => g.kind)).toEqual(expect.arrayContaining(['missing-parent', 'no-server-span', 'handler-not-recorded']))
    for (const gap of gaps) {
      if (gap.kind === 'uncovered-time' && (gap.ms == null || gap.ms * 5 < heuristic.summary.durationMs)) {
        expect(screen.queryByText(gap.message)).toBeNull()
      } else {
        expect(screen.getAllByText(gap.message).length).toBeGreaterThan(0)
      }
    }
    expect(screen.getAllByText('heuristic').length).toBeGreaterThanOrEqual(3)
  })

  it('gaps in the tree are short labels that carry the full wording', () => {
    render(<ExecutionTree view={heuristic} selected={null} onSelect={() => {}} slowMs={200} />)

    const all = (nodes: NodeView[]): NodeView[] => nodes.flatMap(n => [n, ...all(n.children)])
    const gap = all(heuristic.roots).flatMap(n => n.gaps).find(g => g.kind === 'handler-not-recorded')!
    const label = screen.getByText('handler not recorded')
    expect(label.closest('[title]')).toHaveAttribute('title', gap.message)
    // In heuristic (30 ms total), only endpoint's 8.0 ms uncovered-time is >= 20% (6.0 ms); 3.0 ms and 2.0 ms are hidden.
    expect(screen.getByText('8.0 ms not recorded')).toBeInTheDocument()
    expect(screen.queryByText('3.0 ms not recorded')).toBeNull()
    expect(screen.queryByText('2.0 ms not recorded')).toBeNull()
  })

  it('shows uncovered time in the tree only when it is at least 20% of the trace, with the ms value', () => {
    const root = success.roots[0]
    const baseStart = BigInt('1700000000000000000')
    const trace100: TraceView = {
      ...success,
      summary: { ...success.summary, durationMs: 100 },
      roots: [{
        ...root,
        span: { ...root.span, spanId: 'r1', startUnixNano: String(baseStart), endUnixNano: String(baseStart + 100_000_000n), durationMs: 100 },
        gaps: [{ kind: 'uncovered-time', message: '19.9 ms not covered.', ms: 19.9 }],
        children: [
          {
            ...root.children[0],
            span: { ...root.children[0].span, spanId: 'c1', startUnixNano: String(baseStart), endUnixNano: String(baseStart + 50_000_000n), durationMs: 50 },
            gaps: [{ kind: 'uncovered-time', message: '20.0 ms not covered.', ms: 20.0 }],
            children: [],
          },
          {
            ...root.children[0],
            span: { ...root.children[0].span, spanId: 'c2', startUnixNano: String(baseStart + 50_000_000n), endUnixNano: String(baseStart + 100_000_000n), durationMs: 50 },
            gaps: [{ kind: 'uncovered-time', message: '31.7 ms not covered.', ms: 31.7 }],
            children: [],
          },
        ],
      }],
    }

    render(<ExecutionTree view={trace100} selected={null} onSelect={() => {}} slowMs={200} />)

    expect(screen.queryByText('19.9 ms not recorded')).toBeNull()
    expect(screen.getByText('20.0 ms not recorded')).toBeInTheDocument()
    const big = screen.getByText('31.7 ms not recorded')
    expect(big.closest('span[title]')).toHaveAttribute('title', '31.7 ms not covered.')
  })

  it('renders warning gaps in yellow with a triangle and normal gaps in muted text without a triangle', () => {
    const withCycle: TraceView = {
      ...heuristic,
      roots: [
        ...heuristic.roots,
        {
          ...heuristic.roots[1],
          span: { ...heuristic.roots[1].span, spanId: 'cycle-1', name: 'loop' },
          gaps: [{ kind: 'parent-cycle', message: 'Cycle detected.' }],
          children: [],
        },
      ],
    }

    render(<ExecutionTree view={withCycle} selected={null} onSelect={() => {}} slowMs={200} />)

    const warningChip = (label: string) => screen.getByText(label).closest('span[title]')!
    for (const label of ['no server span', 'parent not received', 'parent-cycle']) {
      const chip = warningChip(label)
      expect(chip).toHaveClass('text-gap')
      expect(chip.querySelector('svg')).not.toBeNull()
    }

    const normalChips = [
      screen.getByText('handler not recorded').closest('span[title]')!,
      screen.getByText('8.0 ms not recorded').closest('span[title]')!,
    ]
    for (const chip of normalChips) {
      expect(chip).toHaveClass('text-muted-foreground')
      expect(chip).not.toHaveClass('text-gap')
      expect(chip.querySelector('svg')).toBeNull()
      expect(chip.querySelector('.sr-only')?.textContent).toBe(chip.getAttribute('title'))
    }
  })

  it('marks errors and slow spans', () => {
    render(<ExecutionTree view={failure} selected={null} onSelect={() => {}} slowMs={20} />)

    const handler = items().find(i => within(i).queryByText('handler'))!
    expect(within(handler).getByText('error')).toBeInTheDocument()
    expect(screen.getAllByText('(slow)').length).toBeGreaterThan(0)
  })

  it('strips repeated kind prefixes in tree rows while keeping the recorded name in the tooltip', () => {
    const endpoint = success.roots[0].children[0].children[0].children[0]
    const withHttpPrefix: TraceView = {
      ...success,
      roots: [{
        ...success.roots[0],
        children: [{
          ...success.roots[0].children[0],
          children: [{
            ...success.roots[0].children[0].children[0],
            children: [{
              ...endpoint,
              span: { ...endpoint.span, name: 'endpoint HTTP: POST /api/orders => CreateOrder' },
              children: [
                ...endpoint.children,
                {
                  ...endpoint.children[0],
                  kind: 'action',
                  span: { ...endpoint.children[0].span, spanId: 'act-1', name: 'action OrdersController.Create' },
                  children: [],
                },
                {
                  ...endpoint.children[0],
                  kind: 'internal',
                  span: { ...endpoint.children[0].span, spanId: 'int-1', name: 'handler stays when kind differs' },
                  children: [],
                },
              ],
            }],
          }],
        }],
      }],
    }

    render(<ExecutionTree view={withHttpPrefix} selected={null} onSelect={() => {}} slowMs={200} />)

    const interactionName = within(items()[0]).getByTitle('interaction: Create order')
    expect(interactionName.textContent).toBe('Create order')

    const endpointName = within(items()[3]).getByTitle('endpoint HTTP: POST /api/orders => CreateOrder')
    expect(endpointName.textContent).toBe('POST /api/orders => CreateOrder')

    const handlerName = within(items()[4]).getByTitle('handler Orders.LoadAsync')
    expect(handlerName.textContent).toBe('Orders.LoadAsync')

    const actionRow = items().find(i => i.dataset.spanId === 'act-1')!
    expect(within(actionRow).getByTitle('action OrdersController.Create').textContent).toBe('OrdersController.Create')

    const internalRow = items().find(i => i.dataset.spanId === 'int-1')!
    expect(within(internalRow).getByTitle('handler stays when kind differs').textContent).toBe('handler stays when kind differs')
  })

  it('drops trailing => target from endpoint names only when the route chip is shown', () => {
    const endpoint = heuristic.roots[0].children[0].children[0].children[0]
    const withArrow = (fn: string): TraceView => ({
      ...heuristic,
      roots: [{
        ...heuristic.roots[0],
        children: [{
          ...heuristic.roots[0].children[0],
          children: [{
            ...heuristic.roots[0].children[0].children[0],
            children: [{
              ...endpoint,
              span: { ...endpoint.span, name: 'endpoint HTTP: POST /api/orders => CreateOrder' },
              code: { ...endpoint.code!, function: fn },
            }],
          }],
        }],
      }],
    })

    const { unmount } = render(<ExecutionTree view={withArrow('MinimalApiSample.Orders.OrderEndpoints.CreateOrder')} selected={null} onSelect={() => {}} slowMs={200} />)
    const row = items().find(i => within(i).queryByText('endpoint'))!
    const nameEl = within(row).getByTitle('endpoint HTTP: POST /api/orders => CreateOrder')
    expect(nameEl.textContent).toBe('POST /api/orders')
    expect(within(row).getByText('route → OrderEndpoints.CreateOrder')).toBeInTheDocument()
    unmount()

    render(<ExecutionTree view={withArrow('Program (lambda)')} selected={null} onSelect={() => {}} slowMs={200} />)
    const lambdaRow = items().find(i => within(i).queryByText('endpoint'))!
    expect(within(lambdaRow).getByTitle('endpoint HTTP: POST /api/orders => CreateOrder').textContent).toBe('POST /api/orders')
    expect(within(lambdaRow).getByText('route → Program (lambda)')).toBeInTheDocument()
  })

  it('shows only the marks present in the trace in the legend, and omits the legend when none occur', () => {
    // failure has no route chip (handler ran below endpoint), no heuristic links, and only normal uncovered-time gaps.
    const { unmount: unmountFailure } = render(<ExecutionTree view={failure} selected={null} onSelect={() => {}} slowMs={200} />)
    expect(screen.queryByLabelText('Evidence legend')).toBeNull()
    unmountFailure()

    // success has only a warning gap (no-server-span on http-client); no route chip and no heuristic link.
    const { unmount: unmountSuccess } = render(<ExecutionTree view={success} selected={null} onSelect={() => {}} slowMs={200} />)
    const successLegend = screen.getByLabelText('Evidence legend')
    expect(within(successLegend).getByText('Not visible')).toBeInTheDocument()
    expect(within(successLegend).queryByText('Routing metadata')).toBeNull()
    expect(within(successLegend).queryByText('Linked by timing')).toBeNull()
    expect(within(successLegend).queryByText('Executed')).toBeNull()
    unmountSuccess()

    // heuristic has a visible route chip, heuristic links, and warning gaps.
    render(<ExecutionTree view={heuristic} selected={null} onSelect={() => {}} slowMs={200} />)
    const heuristicLegend = screen.getByLabelText('Evidence legend')
    expect(within(heuristicLegend).getByText('Routing metadata')).toBeInTheDocument()
    expect(within(heuristicLegend).getByText('Linked by timing')).toBeInTheDocument()
    expect(within(heuristicLegend).getByText('Not visible')).toBeInTheDocument()
    expect(within(heuristicLegend).queryByText('Executed')).toBeNull()
  })

  it('deep chains cap their indentation', () => {
    const base = success.roots[0]
    let node: NodeView = { ...base, children: [] }
    for (let i = 0; i < 300; i++) node = { ...base, span: { ...base.span, spanId: `s${i}` }, children: [node] }
    const deep: TraceView = { ...success, roots: [node] }

    render(<ExecutionTree view={deep} selected={null} onSelect={() => {}} slowMs={200} />)

    const last = items().at(-1)!
    expect(last).toHaveAttribute('aria-level', '301')
    const nameCell = last.firstElementChild as HTMLElement
    expect(nameCell.style.paddingLeft).toBe('120px')
    expect(nameCell).toHaveClass('overflow-hidden')
    expect(within(last).getByText('depth 301')).toBeInTheDocument()
  })
})
