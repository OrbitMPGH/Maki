import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect } from 'storybook/test'
import { getJson } from '../../.storybook/mocks/api'
import { downloadingDump, idleDump } from '../../.storybook/mocks/shell/wizard'
import { bodyOf, noText, seeRole, seeText, type Scope } from '../../.storybook/storyHelpers'
import type { DumpProgress } from '../api/hooks'
import { notifications } from '../lib/toast'
import MetadataDumpProgress, { DumpProgressBar } from './MetadataDumpProgress'

const indexingDump: DumpProgress = { ...downloadingDump, phase: 'indexing', indexProgress: 0.42, bytesPerSecond: null, estimatedSecondsRemaining: 75 }
const meta = {
  component: MetadataDumpProgress, tags: ['ai-generated'], parameters: { layout: 'padded' },
  beforeEach: () => { notifications.clean(); return () => notifications.clean() },
} satisfies Meta<typeof MetadataDumpProgress>
export default meta
type Story = StoryObj<typeof meta>
type BarStory = StoryObj<typeof DumpProgressBar>

const toast = (p: DumpProgress, run: (b: Scope) => Promise<unknown>): Story => ({
  parameters: { msw: [getJson('/settings/metadata/dump-progress', p)] },
  play: async ({ canvasElement }) => { await run(bodyOf(canvasElement)) },
})
const bar = (progress: DumpProgress, play?: BarStory['play']): BarStory => ({ render: () => <DumpProgressBar progress={progress} />, ...(play ? { play } : {}) })

export const ToastWhileDownloading = toast(downloadingDump, (b) => seeText(b, 'Downloading metadata database', '62%', /207 MB of 333 MB/))
export const ToastWhileIndexing = toast(indexingDump, (b) => seeText(b, 'Building metadata search indexes', '42%', /left$/))
export const QuietWhenIdle = toast(idleDump, async (b) => { await new Promise((r) => setTimeout(r, 150)); await noText(b, 'Downloading metadata database') })
export const BarDownloading = bar(downloadingDump, async ({ canvas }) => {
  await seeText(canvas, 'Downloading metadata database')
  await seeRole(canvas, 'progressbar', 'Downloading metadata database')
})
export const BarWithoutTotal = bar({ ...downloadingDump, totalBytes: null, bytesPerSecond: null, estimatedSecondsRemaining: null }, async ({ canvas }) => {
  const el = await canvas.findByRole('progressbar', { name: 'Downloading metadata database' })
  await expect(el).toHaveAttribute('data-indeterminate')
  await expect(el).not.toHaveAttribute('aria-valuenow')
})
export const BarIndexing = bar(indexingDump)
export const BarIndexingStarting = bar({ ...indexingDump, indexProgress: 0.01, estimatedSecondsRemaining: null }, async ({ canvas }) => { await seeText(canvas, /only happens once per snapshot/) })
export const BarInstalling = bar({ ...downloadingDump, phase: 'installing' })
