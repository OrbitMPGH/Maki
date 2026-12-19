import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { failApi, getJson, spyJson } from '../../.storybook/mocks/api'
import { pausedAll, pausedSeriesAndDisk, pausedSources } from '../../.storybook/mocks/operations/queue'
import { bodyOf, calledTimes, clickBtn, clickRole, noRole, openDialog, seeRole, seeText, type Scope } from '../../.storybook/storyHelpers'
import { QueuePauseBanner, QueuePauseButton } from './QueuePause'

const meta = { component: QueuePauseButton, tags: ['ai-generated'], parameters: { layout: 'padded' } } satisfies Meta<typeof QueuePauseButton>
export default meta
type Story = StoryObj<typeof meta>
type PlayCtx = Parameters<NonNullable<Story['play']>>[0]

const onPause = fn()
const pause = (run: (d: Scope, u: PlayCtx['userEvent'], b: Scope) => Promise<unknown>, extra?: Partial<Story>): Story => ({
  ...extra,
  play: async ({ canvas, canvasElement, userEvent }) => {
    await run(await openDialog(canvas, userEvent, 'Pause downloads', 'Pause downloads', canvasElement), userEvent, bodyOf(canvasElement))
  },
})
const banner = (data?: Parameters<typeof getJson>[1], play?: Story['play'], canManage = true): Story => ({
  render: () => <QueuePauseBanner canManage={canManage} />,
  ...(data ? { parameters: { msw: [getJson('/queue/pause', data)] } } : {}),
  ...(play ? { play } : {}),
})

export const Default = pause(async (d, u, b) => {
  await waitFor(() => expect(d.getByRole('button', { name: /^What to pause\s*All sources$/ })).toBeVisible())
  await clickBtn(d, u, 'Pause')
  await waitFor(() => expect(b.queryByRole('dialog')).not.toBeInTheDocument())
  await calledTimes(onPause, 1)
  await expect(onPause.mock.calls[0][0]).not.toHaveProperty('source')
}, { parameters: { msw: [spyJson('put', '/queue/pause', onPause, { all: { until: null }, sources: [] })] }, beforeEach: () => onPause.mockClear() })
export const ChooseResumeTime = pause(async (d, u) => {
  await clickBtn(d, u, /^Resume\s*Until I resume$/)
  await clickRole(d, u, 'radio', /^Until a time I choose/)
  await waitFor(() => expect(d.getByLabelText('Resume at')).toBeVisible())
  await waitFor(() => expect(d.getByRole('button', { name: /^Resume\s*Until a time I choose$/ })).toBeVisible())
})
export const PauseFails = pause(async (d, u, b) => {
  await clickBtn(d, u, 'Pause')
  await waitFor(async () => expect(await b.findByText("Couldn't pause the downloads")).toBeVisible())
}, { parameters: { msw: [failApi('put', '/queue/pause', 500, 'nope')] } })

export const BannerEverythingPaused = banner(pausedAll, async ({ canvas }) => { await seeText(canvas, 'Downloads paused'); await seeRole(canvas, 'button', 'Resume') })
export const BannerSourcesPaused = banner(pausedSources, async ({ canvas }) => {
  await seeText(canvas, /Weeb Central paused until/, 'Asura Scans paused')
  await waitFor(() => expect(canvas.getAllByRole('button', { name: 'Resume' })).toHaveLength(2))
})
export const BannerSeriesAndDiskHold = banner(pausedSeriesAndDisk, async ({ canvas }) => {
  await seeText(canvas, /^Downloads for .+ paused$/, /wait for disk space: 3\.2 GB free, 5 GB wanted/)
  await waitFor(() => expect(canvas.getAllByRole('button', { name: 'Resume' })).toHaveLength(1))
})
export const BannerReadOnly = banner(pausedAll, async ({ canvas }) => { await seeText(canvas, 'Downloads paused'); await noRole(canvas, 'button', 'Resume') }, false)
export const BannerNothingPaused = banner()
