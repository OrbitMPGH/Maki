import type { Meta, StoryObj } from '@storybook/react-vite'
import { http, HttpResponse } from 'msw'
import { expect, fn, waitFor, within } from 'storybook/test'
import { api, neverResolve } from '../../../.storybook/mocks/api'
import { chaptersFor, progressFor, seriesMsw } from '../../../.storybook/mocks/series'
import { VolumeShelf, VolumeShelfSkeleton } from './VolumeShelf'

const chapters = chaptersFor(1, { limit: 99, unwanted: Array.from({ length: 27 }, (_, i) => i + 73), missing: [60, 61], specials: [9.5] })
const progress = new Map(progressFor(1, chapters, 40).map((p) => [p.chapterId, p]))
const next = chapters.find((c) => c.number === 41)!

const meta = {
  component: VolumeShelf,
  tags: ['ai-generated'],
  args: {
    series: { id: 1, coverAccent: '#d98a3d' },
    chapters,
    descending: false,
    progress,
    queue: new Map(),
    readTracking: true,
    nextChapterId: next.id,
    canEditMetadata: true,
    canDownload: true,
    selected: null,
    actions: { applyReadState: fn(), applyWanted: fn(), download: fn(), selectChapters: fn(), togglePicks: fn() },
    onOpen: fn(),
  },
  parameters: { layout: 'padded', msw: seriesMsw() },
} satisfies Meta<typeof VolumeShelf>

export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ args, canvas, canvasElement, userEvent }) => {
    await expect(await canvas.findByText('Next is Ch. 41')).toBeVisible()
    await expect(canvas.getByRole('link', { name: /^Read Volume 5, .*41$/ })).toHaveAttribute('href', `/read/${next.id}`)
    await expect(canvas.getByText('2 missing')).toBeVisible()
    await userEvent.click(canvas.getByRole('button', { name: 'Show Volume 3 in the list' }))
    await expect(args.onOpen).toHaveBeenCalledWith(chapters.find((c) => c.volume === 3)!.id)
    await waitFor(() => expect(canvasElement.querySelectorAll('.volume-card-cover > img').length).toBe(6))
  },
}

/** Numbers first, then the covers of volumes on disk: nothing waits for a site. */
export const CoversOnTheirWay: Story = {
  parameters: { msw: [http.get(api('/series/:id/volume-covers/sites'), () => neverResolve()), ...seriesMsw()] },
  play: async ({ canvas, canvasElement }) => {
    await expect(await canvas.findByText('Volume 1')).toBeVisible()
    await waitFor(() => expect(canvasElement.querySelectorAll('.volume-card-cover > img').length).toBe(3))
  },
}

/** A cover that can't be had leaves the number, not a broken picture. */
export const CoversThatFail: Story = {
  parameters: {
    msw: [
      http.get(api('/series/:id/volume-covers'), () => HttpResponse.json({ covers: { 1: '/gone.jpg', 2: '/gone-too.jpg' }, more: false })),
      http.get('/gone*', () => new HttpResponse(null, { status: 404 })),
      ...seriesMsw(),
    ],
  },
  play: async ({ canvas, canvasElement }) => {
    await expect(await canvas.findByText('Volume 1')).toBeVisible()
    await waitFor(() => expect(canvasElement.querySelectorAll('.volume-card-cover > img[src^="/gone"]').length).toBe(2))
    canvasElement.querySelectorAll('.volume-card-cover > img').forEach((img) => img.scrollIntoView())
    await waitFor(() => expect(canvasElement.querySelectorAll('.volume-card-cover > img').length).toBe(0))
  },
}

export const NoCovers: Story = {
  parameters: { msw: [http.get(api('/series/:id/volume-covers'), () => HttpResponse.json({ covers: {}, more: false })), ...seriesMsw()] },
}

export const TwoVolumes: Story = {
  args: { chapters: chapters.filter((c) => c.volume !== null && c.volume <= 2), nextChapterId: null },
}

export const NotInAVolumeYet: Story = {
  args: { chapters: chapters.map((c) => (c.number !== null && c.number > 63 ? { ...c, volume: null } : c)) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Not in a volume yet')).toBeVisible()
  },
}

/** Whole volumes are picked; the open books step aside. */
export const Selecting: Story = {
  args: { selected: new Set(chapters.filter((c) => c.volume === 2 || c.number === 1).map((c) => c.id)) },
  play: async ({ args, canvas, userEvent }) => {
    await expect(await canvas.findByRole('button', { name: 'Select Volume 2' })).toHaveAttribute('aria-pressed', 'true')
    await expect(canvas.getByRole('button', { name: 'Select Volume 1' })).toHaveAttribute('aria-pressed', 'mixed')
    await userEvent.click(canvas.getByRole('button', { name: 'Select Volume 3' }))
    await expect(args.actions.togglePicks).toHaveBeenCalledWith(chapters.filter((c) => c.volume === 3).map((c) => c.id))
    await expect(canvas.queryByRole('link', { name: /^Read Volume/ })).toBeNull()
  },
}

export const Menu: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Actions for Volume 7' }))
    const body = within(canvasElement.ownerDocument.body)
    for (const name of ['Mark read', 'Mark unread', 'Download 2 missing', "Don't want", 'Select these chapters']) {
      await waitFor(() => expect(body.getByRole('menuitem', { name })).toBeVisible())
    }
  },
}

export const Phone: Story = {
  globals: { viewport: { value: 'mobile1', isRotated: false } },
}

export const Loading: Story = {
  render: () => <VolumeShelfSkeleton />,
}
