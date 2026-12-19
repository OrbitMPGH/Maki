import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn } from 'storybook/test'
import { hoursAgo } from '../../.storybook/mocks/api'
import { sourceOrderFor } from '../../.storybook/mocks/series'
import { clickBtn, noRole, seeText, withMaxWidth } from '../../.storybook/storyHelpers'
import type { ScoutSnapshot, SourceOrderDto } from '../api/upgrades'
import { MeasureProgress, MeasureResult, ScoutCell } from './SourceMeasurePanel'

const base = sourceOrderFor(1)
const [first, second] = base.order
type Src = ScoutSnapshot['sources'][number]
const src = (mappingId: number, state: Src['state'], done = 3, measured = done, problem: Src['problem'] = null, planned = 3): Src =>
  ({ mappingId, state, planned, done, measured, problem })
const scout = (overrides: Partial<ScoutSnapshot> = {}): ScoutSnapshot => ({
  running: false, probes: 9, done: 9, measured: 6, startedAtUtc: hoursAgo(1), finishedAtUtc: hoursAgo(1),
  chapters: ['Ch. 12', 'Ch. 60', 'Ch. 131'], sources: [src(first, 'done'), src(second, 'done'), src(13, 'skipped', 0, 0, null, 0)], ...overrides,
})
const orderWith = (overrides: Partial<SourceOrderDto>): SourceOrderDto => ({ ...base, ...overrides })
const labelOf = (id: number) => (id === first ? 'MangaDex' : id === second ? 'Comick' : 'Weeb Central')
const meta = {
  component: MeasureResult, tags: ['ai-generated'], decorators: [withMaxWidth(640)],
  args: {
    order: orderWith({ mode: 'manual', order: [second, first], qualityOrder: [first, second], scout: scout() }),
    label: labelOf, needsFlareSolverr: (id: number) => id < 0, busy: null, onUseQuality: fn(), onReorder: fn(), onDismiss: fn(),
  },
} satisfies Meta<typeof MeasureResult>
export default meta
type Story = StoryObj<typeof meta>

export const ResultSuggestsReorder: Story = {
  play: async ({ args, canvas, userEvent }) => {
    await seeText(canvas, /By measured quality, downloads would try MangaDex first/)
    await clickBtn(canvas, userEvent, 'Use best quality first')
    await expect(args.onUseQuality).toHaveBeenCalledOnce()
    await clickBtn(canvas, userEvent, 'Reorder priority to match')
    await expect(args.onReorder).toHaveBeenCalledOnce()
  },
}
export const ResultAlreadyBest: Story = {
  args: { order: orderWith({ mode: 'manual', order: [first, second], qualityOrder: [first, second], scout: scout() }) },
  play: async ({ canvas }) => { await seeText(canvas, /already tried first/); await noRole(canvas, 'button', 'Use best quality first') },
}
export const ResultInQualityMode: Story = { args: { order: orderWith({ mode: 'quality', qualityOrder: [first, second], scout: scout() }) } }
export const ResultNothingMeasured: Story = {
  args: {
    order: orderWith({ scout: scout({ measured: 0, sources: [src(first, 'failed', 3, 0, 'failed'), src(second, 'failed', 3, 0, 'cooldown')] }) }),
    needsFlareSolverr: (id) => id === second,
  },
}
export const ResultAdoptRunning: Story = { args: { busy: 'quality' } }
export const Measuring: StoryObj<typeof MeasureProgress> = {
  render: () => (
    <div style={{ maxWidth: 640 }}>
      <MeasureProgress order={orderWith({ scout: scout({ running: true, done: 4, finishedAtUtc: null, sources: [src(first, 'measuring', 1), src(second, 'waiting', 0)] }) })} />
    </div>
  ),
}
const cellRows: [Src, boolean][] = [
  [src(1, 'waiting', 0), false], [src(1, 'measuring', 2), false],
  [src(1, 'failed', 3, 0, 'cooldown'), false], [src(1, 'failed', 3, 0, 'failed'), true], [src(1, 'skipped', 0, 0, null, 0), false],
]
export const ScoutCells: StoryObj<typeof ScoutCell> = {
  render: () => <div style={{ display: 'flex', flexDirection: 'column', gap: 12 }}>{cellRows.map(([p, f], i) => <ScoutCell key={i} progress={p} needsFlareSolverr={f} />)}</div>,
}
