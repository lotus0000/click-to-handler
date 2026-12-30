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

  it('a healthy request has no notes, and the link by timing is marked once, on the click', () => {
    render(<ExecutionTree view={heuristic} selected={null} onSelect={() => {}} slowMs={200} />)

    expect(items().filter(i => within(i).queryByText('linked by timing')).map(i => within(i).queryByText('interaction') !== null)).toEqual([true])
    expect(screen.getByText('linked by timing')).toHaveAttribute('title', 'A request that starts within a second after a click is joined to it')
    expect(document.querySelector('.border-dashed, .outline-dashed')).toBeNull()
    expect(screen.queryByText(/not recorded/)).toBeNull()
    expect(screen.queryByText(/were spent in this step itself/)).toBeNull()
    expect(screen.queryByLabelText('Evidence legend')).toBeNull()
  })

  it('real problems stay in the tree, short, with the full wording', () => {
    const withCycle: TraceView = {
      ...heuristic,
      roots: [...heuristic.roots, { ...heuristic.roots[1], span: { ...heuristic.roots[1].span, spanId: 'cycle-1' }, gaps: [{ kind: 'parent-cycle', message: 'Cycle detected.' }], children: [] }],
    }
    render(<ExecutionTree view={withCycle} selected={null} onSelect={() => {}} slowMs={200} />)

    for (const label of ['no server span', 'parent not received', 'parent-cycle']) {
      const chip = screen.getByText(label).closest('span[title]')!
      expect(chip).toHaveClass('text-gap')
      expect(chip.querySelector('svg')).not.toBeNull()
      expect(chip.querySelector('.sr-only')?.textContent).toBe(chip.getAttribute('title'))
    }
  })

  it('an inline endpoint is named by its place', () => {
    const endpoint = success.roots[0].children[0].children[0].children[0]
    const lambda = { ...endpoint.children[0], code: { ...endpoint.code!, function: 'Program (lambda)', evidence: 'executed', place: 'Program.cs:30' }, span: { ...endpoint.span, name: 'handler Program (lambda)' }, children: [] }
    render(<ExecutionTree view={{ ...success, roots: [lambda] }} selected={null} onSelect={() => {}} slowMs={200} />)
    expect(screen.getByText('Program.cs:30')).toBeInTheDocument()
  })

  it('a duration never breaks into two lines', () => {
    render(<ExecutionTree view={failure} selected={null} onSelect={() => {}} slowMs={200} />)
    expect(screen.getByText('22.0 ms')).toHaveClass('whitespace-nowrap')
  })

  it('marks errors and slow spans', () => {
    render(<ExecutionTree view={failure} selected={null} onSelect={() => {}} slowMs={20} />)

    const handler = items().find(i => within(i).queryByText('handler'))!
    // The red name and bar say it; the word is for screen readers.
    expect(within(handler).getByText('error')).toHaveClass('sr-only')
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
