import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, daysAgo, getFail, hoursAgo } from '../../../.storybook/mocks/api'
import { makeManifest } from '../../../.storybook/mocks/entry/fixtures'
import { clickBtn, noRole, seeRole, seeText, textPlay } from '../../../.storybook/storyHelpers'
import type { ReaderManifest } from '../../api/reader'
import type { OfflineChapter } from '../../pwa/contract'
import { OfflineHome } from './OfflineHome'

const manifests: ReaderManifest[] = [
  makeManifest({ chapterId: 9011, seriesId: 1, label: 'Chapter 11', number: 11, completed: true }),
  makeManifest({ chapterId: 9012, seriesId: 1, label: 'Chapter 12', number: 12, resumePage: 9 }),
  makeManifest({ chapterId: 9013, seriesId: 1, label: 'Chapter 13', number: 13 }),
  makeManifest({ chapterId: 9031, seriesId: 3, label: 'Chapter 61', number: 61 }),
  makeManifest({ chapterId: 9032, seriesId: 3, label: 'Chapter 62', number: 62 }),
  makeManifest({ chapterId: 9051, seriesId: 5, label: 'Volume 2', number: 2 }),
]
const savedAt: Record<number, string> = { 1: daysAgo(3), 3: hoursAgo(5), 5: daysAgo(1) }
const records = new Map<number, OfflineChapter>(
  manifests.map((m) => [m.chapterId, {
    userId: 1, chapterId: m.chapterId, seriesId: m.seriesId, pageVersion: 'v1',
    pageCount: m.pageCount, bytes: 9_400_000, savedAt: savedAt[m.seriesId], reason: 'manual', state: 'saved',
  }]),
)
const byId = new Map(manifests.map((m) => [m.chapterId, m]))
const savedManifests = http.get(api('/reader/chapter/:id'), ({ params }) => {
  const m = byId.get(Number(params.id))
  return m ? HttpResponse.json(m) : HttpResponse.json({ code: 'offline.unavailable' }, { status: 503 })
})

const meta = {
  component: OfflineHome, tags: ['ai-generated'], args: { supported: true, controlled: true, records, onRetry: fn() },
  parameters: { layout: 'padded', msw: [savedManifests] },
} satisfies Meta<typeof OfflineHome>
export default meta
type Story = StoryObj<typeof meta>

export const SavedChapters: Story = {
  play: async ({ canvas, args, userEvent }) => {
    await expect(await canvas.findByRole('heading', { level: 2, name: /saved on this device/i })).toBeVisible()
    await waitFor(() => expect(canvas.getAllByRole('link', { name: /chapter|volume/i })).toHaveLength(3))
    const [first] = canvas.getAllByRole('link', { name: /chapter|volume/i })
    await expect(first).toHaveAttribute('href', '/read/9012')
    await expect(first).toHaveTextContent('Resume')
    await expect(first).toHaveTextContent('3 saved')
    await clickBtn(canvas, userEvent, 'Try again')
    await waitFor(() => expect(args.onRetry).toHaveBeenCalled())
  },
}
export const NothingSaved: Story = {
  args: { records: new Map() },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { level: 2, name: "You're offline" })).toBeVisible()
    await seeRole(canvas, 'link', 'Offline reading')
  },
}
export const SavedButTabUncontrolled: Story = {
  args: { controlled: false },
  play: async ({ canvas }) => {
    await seeText(canvas, /6 chapters are saved on this device/i)
    await seeRole(canvas, 'button', 'Reload')
    await noRole(canvas, 'heading', /saved on this device/i)
  },
}
export const SavedButUnreadable: Story = {
  parameters: { msw: [getFail('/reader/chapter/:id', 503, undefined, 'offline.unavailable')] },
  play: textPlay("The saved chapters wouldn't open"),
}
export const OfflineUnsupported: Story = {
  args: { supported: false, records: new Map() },
  play: async ({ canvas }) => { await seeText(canvas, /needs Maki opened over HTTPS/i); await noRole(canvas, 'link', 'Offline reading') },
}
