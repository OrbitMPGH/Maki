import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { failApi, getFail, getJson, postJson } from '../../.storybook/mocks/api'
import { compareSnapshot, seriesMsw } from '../../.storybook/mocks/series'
import { bodyOf, clickBtn, clickRole, dialogOf, phoneViewport, seeText } from '../../.storybook/storyHelpers'
import type { CompareSnapshot } from '../api/types'
import { SourceCompareModal } from './SourceCompareModal'

const snap = (snapshot: CompareSnapshot) => ({
  parameters: { msw: seriesMsw(getJson('/sourcemapping/compare', snapshot), postJson('/sourcemapping/compare', snapshot)) },
})
const modal = (el: HTMLElement, name: string | RegExp = 'Compare sources') => bodyOf(el).findByRole('dialog', { name })
const pickArgs = { mode: 'pick' as const, chapter: { id: 1120, number: 12, label: 'Ch.12', currentSourceName: 'mangadex' } }
const meta = { component: SourceCompareModal, tags: ['ai-generated'], args: { seriesId: 1, opened: true, onClose: fn() }, parameters: { msw: seriesMsw() } } satisfies Meta<typeof SourceCompareModal>
export default meta
type Story = StoryObj<typeof meta>

export const ThreeSources: Story = {
  play: async ({ canvasElement }) => {
    const d = await dialogOf('Compare sources', canvasElement)
    await seeText(d, 'Source A', 'Source B')
    await expect((await d.findByText('The source did not answer in time')).closest('.note')).toHaveAttribute('data-tone', 'danger')
  },
}
export const MoveColumnsWithoutDragging: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const el = await modal(canvasElement), d = within(el)
    await d.findByText('Source A')
    const names = () => [...el.querySelectorAll('.compare-panel')].map((p) => p.querySelector('[data-truncate]')?.textContent)
    const [first, second] = names()
    await clickBtn(d, userEvent, `Move ${first} right`)
    await waitFor(() => expect(names().slice(0, 2)).toEqual([second, first]))
    await expect(d.getByRole('button', { name: `Move ${second} left` })).toBeDisabled()
    d.getByRole('button', { name: `Move ${first} left` }).focus()
    await userEvent.keyboard('{Enter}')
    await waitFor(() => expect(names().slice(0, 2)).toEqual([first, second]))
    await waitFor(() => expect(d.getByRole('button', { name: `Move ${first} right` })).toHaveFocus())
  },
}
export const ZoomFromKeyboard: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const [page] = await (await dialogOf('Compare sources', canvasElement)).findAllByRole('button', { name: /^Open row 1 from Source [A-Z] at full size$/ })
    page.focus()
    await userEvent.keyboard('{Enter}')
    const zoom = await dialogOf('Page at full size', canvasElement)
    const previous = zoom.getByRole('button', { name: 'Previous page' })
    await expect(previous).toHaveAttribute('aria-disabled', 'true')
    await userEvent.click(zoom.getByRole('button', { name: 'Next page' }))
    await waitFor(() => expect(zoom.getByText(/, row 2 of 3$/)).toBeInTheDocument())
    await expect(previous).not.toHaveAttribute('aria-disabled')
    previous.focus()
    await userEvent.keyboard('{Enter}')
    await waitFor(() => expect(zoom.getByText(/, row 1 of 3$/)).toBeInTheDocument())
    await expect(previous).toHaveAttribute('aria-disabled', 'true')
    await expect(previous).toHaveFocus()
  },
}
export const ZoomOnNarrowPhone: Story = {
  ...phoneViewport,
  play: async ({ canvasElement, userEvent }) => {
    const [page] = await (await dialogOf('Compare sources', canvasElement)).findAllByRole('button', { name: /^Open row 1 from Source [A-Z] at full size$/ })
    await userEvent.click(page)
    const zoomEl = await modal(canvasElement, 'Page at full size'), zoom = within(zoomEl)
    await expect(window.innerWidth).toBeLessThanOrEqual(320)
    const edge = Math.min(window.innerWidth, zoomEl.getBoundingClientRect().right)
    for (const btn of zoom.getAllByRole('button')) await expect(btn.getBoundingClientRect().right).toBeLessThanOrEqual(edge)
    await expect(zoom.getByRole('button', { name: 'Close' }).getBoundingClientRect().left).toBeGreaterThanOrEqual(zoomEl.getBoundingClientRect().left)
  },
}
export const RevealSourceNames: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const d = await dialogOf('Compare sources', canvasElement)
    await seeText(d, 'Source A')
    await clickRole(d, userEvent, 'switch', /Hide source names/)
    await seeText(d, 'MangaDex')
  },
}
export const StillFetching: Story = snap(compareSnapshot(1, {
  running: true,
  panels: compareSnapshot(1).panels.map((p, i) => ({ ...p, status: i === 0 ? 'ready' : i === 1 ? 'fetching' : 'listing', pages: i === 0 ? p.pages : [], quality: null })),
}))
export const SourcesShareNoChapter: Story = snap(compareSnapshot(1, { mixedChapters: true, commonChapters: [], pagesAligned: false }))
export const UnalignedEdition: Story = snap(compareSnapshot(1, { panels: compareSnapshot(1).panels.map((p, i) => (i === 1 ? { ...p, aligned: false } : p)) }))
export const SingleSource: Story = snap(compareSnapshot(1, { pagesAligned: false, panels: compareSnapshot(1).panels.slice(0, 1) }))
export const PickBetterCopy: Story = {
  args: pickArgs,
  play: async ({ canvasElement }) => {
    const d = await dialogOf(/find a better copy of ch\.12/i, canvasElement)
    await waitFor(() => expect(d.getAllByRole('button', { name: 'Use this copy' }).length).toBeGreaterThan(0))
  },
}
export const UpscaledCopy: Story = {
  args: pickArgs,
  ...snap(compareSnapshot(1, {
    panels: compareSnapshot(1).panels.map((p, i) =>
      i === 0 && p.quality ? { ...p, quality: { ...p.quality, score: 24, isUpgrade: false, reason: 'score_not_higher', resolutionPoints: -10, upscaledFromWidth: 800 } } : p,
    ),
  })),
  play: async ({ canvasElement }) => { await seeText(await dialogOf(/find a better copy of ch\.12/i, canvasElement), 'Upscaled') },
}
export const ReaderCompares: Story = { parameters: { auth: 'reader', msw: seriesMsw() }, play: async ({ canvasElement }) => { await modal(canvasElement) } }
export const CompareFails: Story = {
  parameters: { msw: seriesMsw(getFail('/sourcemapping/compare', 500), failApi('post', '/sourcemapping/compare', 500, 'The comparison could not start')) },
}
