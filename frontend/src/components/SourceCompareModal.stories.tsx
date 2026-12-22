import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failWith } from '../../.storybook/mocks/api'
import { compareSnapshot, seriesMsw } from '../../.storybook/mocks/series'
import type { CompareSnapshot } from '../api/types'
import { SourceCompareModal } from './SourceCompareModal'

const snapshotMsw = (snapshot: CompareSnapshot) =>
  seriesMsw(
    http.get(api('/sourcemapping/compare'), () => HttpResponse.json(snapshot)),
    http.post(api('/sourcemapping/compare'), () => HttpResponse.json(snapshot)),
  )

const meta = {
  component: SourceCompareModal,
  tags: ['ai-generated'],
  args: { seriesId: 1, opened: true, onClose: fn() },
  parameters: { msw: seriesMsw() },
} satisfies Meta<typeof SourceCompareModal>

export default meta
type Story = StoryObj<typeof meta>

const dialogOf = (canvasElement: HTMLElement) => within(canvasElement.ownerDocument.body).findByRole('dialog', { name: 'Compare sources' })

export const ThreeSources: Story = {
  play: async ({ canvasElement }) => {
    const dialog = await dialogOf(canvasElement)
    await expect(await within(dialog).findByText('Source A')).toBeVisible()
    await expect(await within(dialog).findByText('Source B')).toBeVisible()
    const failed = await within(dialog).findByText('The source did not answer in time')
    await expect(failed.closest('.note')).toHaveAttribute('data-tone', 'danger')
  },
}


/** Move left and right set the order without a drag, for touch and the keyboard. */
export const MoveColumnsWithoutDragging: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const dialog = await dialogOf(canvasElement)
    await within(dialog).findByText('Source A')
    const names = () => [...dialog.querySelectorAll('.compare-panel')].map((p) => p.querySelector('[data-truncate]')?.textContent)
    const [first, second] = names()
    await userEvent.click(await within(dialog).findByRole('button', { name: `Move ${first} right` }))
    await waitFor(() => expect(names().slice(0, 2)).toEqual([second, first]))
    await expect(within(dialog).getByRole('button', { name: `Move ${second} left` })).toBeDisabled()
    // From the keyboard: moving a column to the end keeps focus on it, on the arrow still enabled.
    within(dialog).getByRole('button', { name: `Move ${first} left` }).focus()
    await userEvent.keyboard('{Enter}')
    await waitFor(() => expect(names().slice(0, 2)).toEqual([first, second]))
    await waitFor(() => expect(within(dialog).getByRole('button', { name: `Move ${first} right` })).toHaveFocus())
  },
}

/** Each page is a named button that opens the full-size view from the keyboard, where buttons also step the rows. */
export const ZoomFromKeyboard: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const dialog = await dialogOf(canvasElement)
    const [page] = await within(dialog).findAllByRole('button', { name: /^Open row 1 from Source [A-Z] at full size$/ })
    page.focus()
    await userEvent.keyboard('{Enter}')
    const body = within(canvasElement.ownerDocument.body)
    const zoom = await body.findByRole('dialog', { name: 'Page at full size' })
    const previous = within(zoom).getByRole('button', { name: 'Previous page' })
    await expect(previous).toHaveAttribute('aria-disabled', 'true')
    await userEvent.click(within(zoom).getByRole('button', { name: 'Next page' }))
    await waitFor(() => expect(within(zoom).getByText(/, row 2 of 3$/)).toBeInTheDocument())
    await expect(previous).not.toHaveAttribute('aria-disabled')
    // Back at the first row the button turns inert but keeps focus.
    previous.focus()
    await userEvent.keyboard('{Enter}')
    await waitFor(() => expect(within(zoom).getByText(/, row 1 of 3$/)).toBeInTheDocument())
    await expect(previous).toHaveAttribute('aria-disabled', 'true')
    await expect(previous).toHaveFocus()
  },
}

/** At 320px the zoom view's controls wrap, and Close stays inside the dialog. */
export const ZoomOnNarrowPhone: Story = {
  parameters: { viewport: { defaultViewport: 'mobile1' } },
  globals: { viewport: { value: 'mobile1', isRotated: false } },
  play: async ({ canvasElement, userEvent }) => {
    const dialog = await dialogOf(canvasElement)
    const [page] = await within(dialog).findAllByRole('button', { name: /^Open row 1 from Source [A-Z] at full size$/ })
    await userEvent.click(page)
    const zoom = await within(canvasElement.ownerDocument.body).findByRole('dialog', { name: 'Page at full size' })
    await expect(window.innerWidth).toBeLessThanOrEqual(320)
    const close = within(zoom).getByRole('button', { name: 'Close' })
    const edge = Math.min(window.innerWidth, zoom.getBoundingClientRect().right)
    for (const button of within(zoom).getAllByRole('button')) {
      await expect(button.getBoundingClientRect().right).toBeLessThanOrEqual(edge)
    }
    await expect(close.getBoundingClientRect().left).toBeGreaterThanOrEqual(zoom.getBoundingClientRect().left)
  },
}

export const RevealSourceNames: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const dialog = await dialogOf(canvasElement)
    await expect(await within(dialog).findByText('Source A')).toBeVisible()
    await userEvent.click(await within(dialog).findByRole('switch', { name: /Hide source names/ }))
    await expect(await within(dialog).findByText('MangaDex')).toBeVisible()
  },
}

export const StillFetching: Story = {
  parameters: {
    msw: snapshotMsw(
      compareSnapshot(1, {
        running: true,
        panels: compareSnapshot(1).panels.map((p, i) => ({ ...p, status: i === 0 ? 'ready' : i === 1 ? 'fetching' : 'listing', pages: i === 0 ? p.pages : [], quality: null })),
      }),
    ),
  },
}

export const SourcesShareNoChapter: Story = {
  parameters: { msw: snapshotMsw(compareSnapshot(1, { mixedChapters: true, commonChapters: [], pagesAligned: false })) },
}

export const UnalignedEdition: Story = {
  parameters: {
    msw: snapshotMsw(
      compareSnapshot(1, { panels: compareSnapshot(1).panels.map((p, i) => (i === 1 ? { ...p, aligned: false } : p)) }),
    ),
  },
}

export const SingleSource: Story = {
  parameters: {
    msw: snapshotMsw(compareSnapshot(1, { pagesAligned: false, panels: compareSnapshot(1).panels.slice(0, 1) })),
  },
}

export const PickBetterCopy: Story = {
  args: {
    mode: 'pick',
    chapter: { id: 1120, number: 12, label: 'Ch.12', currentSourceName: 'mangadex' },
  },
  play: async ({ canvasElement }) => {
    const dialog = await within(canvasElement.ownerDocument.body).findByRole('dialog', { name: /find a better copy of ch\.12/i })
    await waitFor(() => expect((within(dialog).getAllByRole('button', { name: 'Use this copy' })).length).toBeGreaterThan(0))
  },
}

export const UpscaledCopy: Story = {
  args: {
    mode: 'pick',
    chapter: { id: 1120, number: 12, label: 'Ch.12', currentSourceName: 'mangadex' },
  },
  parameters: {
    msw: snapshotMsw(
      compareSnapshot(1, {
        panels: compareSnapshot(1).panels.map((p, i) =>
          i === 0 && p.quality
            ? {
                ...p,
                quality: {
                  ...p.quality,
                  score: 24,
                  isUpgrade: false,
                  reason: 'score_not_higher',
                  resolutionPoints: -10,
                  upscaledFromWidth: 800,
                },
              }
            : p,
        ),
      }),
    ),
  },
  play: async ({ canvasElement }) => {
    const dialog = await within(canvasElement.ownerDocument.body).findByRole('dialog', { name: /find a better copy of ch\.12/i })
    await expect(await within(dialog).findByText('Upscaled')).toBeVisible()
  },
}

export const ReaderCompares: Story = {
  parameters: { auth: 'reader', msw: seriesMsw() },
  play: async ({ canvasElement }) => {
    await dialogOf(canvasElement)
  },
}

export const CompareFails: Story = {
  parameters: {
    msw: seriesMsw(
      http.get(api('/sourcemapping/compare'), () => failWith(500)),
      http.post(api('/sourcemapping/compare'), () => failWith(500, 'The comparison could not start')),
    ),
  },
}
