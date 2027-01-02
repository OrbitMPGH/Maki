import { Activity, useState } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failWith, neverResolve } from '../../../.storybook/mocks/api'
import { catchUp, catchUpSeries, catchUpUntimed, sitting } from '../../../.storybook/mocks/home'
import { bindSitting, getSitting, resetSitting } from '../../lib/sitting'
import { CatchUp } from './CatchUp'
import '../../styles/home.css'
import '../../styles/hero-views.css'

const clean = () => {
  localStorage.removeItem('maki-catch-up-amount')
  resetSitting()
  return () => resetSitting()
}

const meta = {
  component: CatchUp,
  tags: ['ai-generated'],
  args: { catchUp },
  parameters: { layout: 'padded' },
  beforeEach: clean,
} satisfies Meta<typeof CatchUp>

export default meta
type Story = StoryObj<typeof meta>
type PlayArgs = Parameters<NonNullable<Story['play']>>[0]

async function openPanel({ canvas, canvasElement, userEvent }: Pick<PlayArgs, 'canvas' | 'canvasElement' | 'userEvent'>, name: RegExp) {
  await userEvent.click(await canvas.findByRole('button', { name }))
  const panel = within(await within(canvasElement.ownerDocument.body).findByRole('dialog'))
  return panel
}

export const NewChapters: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('button', { name: 'Catch up, 3 new about 29 min' })).toBeVisible()
  },
}

export const NothingNew: Story = {
  args: { catchUp: { series: 3, newChapters: 0, newSeconds: null } },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('button', { name: 'Read for a while' })).toBeVisible()
  },
}

export const NothingToPlay: Story = {
  args: { catchUp: null },
  play: async ({ canvas }) => {
    await expect(canvas.queryByRole('button')).toBeNull()
  },
}

export const Panel: Story = {
  play: async (args) => {
    const panel = await openPanel(args, /^Catch up/)
    await expect(await panel.findByRole('button', { name: 'Everything new, 29 min' })).toHaveAttribute('aria-pressed', 'true')
    await expect(await panel.findByRole('link', { name: 'Start, about 29 min' })).toHaveAttribute('href', '/read/1132')
    await expect(panel.getByText('Ch. 132 to 133')).toBeVisible()
    await expect(panel.getByText('Ch. 19, from page 9')).toBeInTheDocument()
    await args.userEvent.click(panel.getByRole('button', { name: '15 min' }))
    await expect(await panel.findByRole('link', { name: 'Start, about 10 min' })).toBeVisible()
  },
}

export const LeavingOneOutAndAddingAnother: Story = {
  play: async (args) => {
    const panel = await openPanel(args, /^Catch up/)
    const [first] = catchUpSeries
    const partway = catchUpSeries[2]
    await args.userEvent.click(await panel.findByRole('button', { name: `Leave out ${first.seriesTitle}` }))
    await expect(await panel.findByRole('link', { name: 'Start, about 10 min' })).toHaveAttribute('href', '/read/6151')
    await args.userEvent.click(panel.getByRole('button', { name: `Add ${partway.seriesTitle}` }))
    await expect(await panel.findByRole('link', { name: 'Start, about 16 min' })).toBeVisible()
  },
}

export const OrderByKeyboard: Story = {
  play: async (args) => {
    const panel = await openPanel(args, /^Catch up/)
    const [first, second] = catchUpSeries
    const grip = await panel.findByRole('button', { name: `Move ${first.seriesTitle}` })
    grip.focus()
    await args.userEvent.keyboard('{ArrowDown}')
    await waitFor(() => expect(panel.getByRole('link', { name: /^Start/ })).toHaveAttribute('href', `/read/${second.chapters[0].chapterId}`))
    await expect(panel.getByRole('button', { name: `Move ${first.seriesTitle}` })).toHaveFocus()
    await args.userEvent.click(panel.getByRole('link', { name: /^Start/ }))
    await expect(getSitting().sitting?.series.map((s) => s.id)).toEqual([second.seriesId, first.seriesId])
  },
}

export const WithoutAPace: Story = {
  args: { catchUp: { series: 5, newChapters: 0, newSeconds: null } },
  parameters: {
    msw: [http.get(api('/home/catch-up'), () => HttpResponse.json({ series: catchUpUntimed.filter((s) => s.group !== 'new') }))],
  },
  play: async (args) => {
    const panel = await openPanel(args, /^Read for a while/)
    await expect(await panel.findByRole('button', { name: '5 chapters' })).toHaveAttribute('aria-pressed', 'true')
    await expect(await panel.findByRole('link', { name: 'Start, 5 chapters' })).toBeVisible()
    await expect(panel.queryByText(/min/)).toBeNull()
  },
}

export const LeftUnfinished: Story = {
  beforeEach: () => {
    // Kept for the account the button binds as it draws.
    bindSitting(null)
    localStorage.setItem('maki-sitting:1', JSON.stringify(sitting({ done: [1132], current: 1132 })))
  },
  play: async (args) => {
    const panel = await openPanel(args, /^Go on, 3 left/)
    await expect(await panel.findByRole('link', { name: /^Go on, about/ })).toHaveAttribute('href', '/read/1133')
    await args.userEvent.click(panel.getByRole('button', { name: 'Make a new list' }))
    await expect(await panel.findByRole('button', { name: '30 min' })).toBeVisible()
  },
}

export const PanelLoading: Story = {
  parameters: { msw: [http.get(api('/home/catch-up'), () => neverResolve())] },
  play: async (args) => {
    const panel = await openPanel(args, /^Catch up/)
    await expect(panel.queryByRole('link')).toBeNull()
  },
}

export const PanelFailed: Story = {
  parameters: { msw: [http.get(api('/home/catch-up'), () => failWith(500))] },
  play: async (args) => {
    const panel = await openPanel(args, /^Catch up/)
    await expect(await panel.findByRole('button', { name: 'Retry' })).toBeVisible()
  },
}

/** Home is kept behind the page Start leads to. */
export const ClosedOnTheWayBack: Story = {
  render: function Kept(args) {
    const [away, setAway] = useState(false)
    return (
      <>
        <button type="button" data-testid="leave" onClick={() => setAway(!away)} />
        <Activity mode={away ? 'hidden' : 'visible'}>
          <CatchUp {...args} />
        </Activity>
      </>
    )
  },
  play: async (args) => {
    const body = within(args.canvasElement.ownerDocument.body)
    await openPanel(args, /^Catch up/)
    args.canvas.getByTestId('leave').click()
    await waitFor(() => expect(args.canvas.queryByRole('button', { name: /^Catch up/ })).toBeNull())
    args.canvas.getByTestId('leave').click()
    await expect(await args.canvas.findByRole('button', { name: /^Catch up/ })).toHaveAttribute('aria-expanded', 'false')
    await expect(body.queryByRole('dialog')).toBeNull()
  },
}

export const SheetOnAPhone: Story = {
  globals: { viewport: { value: 'mobile1', isRotated: false } },
  play: async (args) => {
    const panel = await openPanel(args, /^Catch up/)
    await expect(await panel.findByRole('link', { name: /^Start/ })).toBeVisible()
  },
}
