import { failApi, getJson, spyJson } from '@sb/mocks/api'
import { pausedAll, pausedSeriesAndDisk, pausedSources } from '@sb/mocks/operations/queue'
import { bodyOf, calledTimes, clickBtn, clickRole, expect, fn, noRole, openDialog, roleCount, seeRole, seeText, wf, type Meta, type Scope, type StoryObj } from '@sb/storyHelpers'
import { QueuePauseBanner, QueuePauseButton } from './QueuePause'

const meta = { component: QueuePauseButton, tags: ['ai-generated'], parameters: { layout: 'padded' } } satisfies Meta<typeof QueuePauseButton>
export default meta
type Story = StoryObj<typeof meta>
type PlayCtx = Parameters<NonNullable<Story['play']>>[0]
const onPause = fn()
const pause = (run: (d: Scope, u: PlayCtx['userEvent'], b: Scope) => Promise<unknown>, extra?: Partial<Story>): Story => ({
  ...extra,
  play: async ({ canvas, canvasElement, userEvent }) => { await run(await openDialog(canvas, userEvent, 'Pause downloads', 'Pause downloads', canvasElement), userEvent, bodyOf(canvasElement)) },
})
const banner = (data?: Parameters<typeof getJson>[1], play?: Story['play'], canManage = true): Story => ({
  render: () => <QueuePauseBanner canManage={canManage} />, ...(data ? { parameters: { msw: [getJson('/queue/pause', data)] } } : {}), ...(play ? { play } : {}),
})
export const Default = pause(async (d, u, b) => {
  await wf(() => expect(d.getByRole('button', { name: /^What to pause\s*All sources$/ })).toBeVisible())
  await clickBtn(d, u, 'Pause')
  await wf(() => expect(b.queryByRole('dialog')).not.toBeInTheDocument())
  await calledTimes(onPause, 1)
  await expect(onPause.mock.calls[0][0]).not.toHaveProperty('source')
}, { parameters: { msw: [spyJson('put', '/queue/pause', onPause, { all: { until: null }, sources: [] })] }, beforeEach: () => onPause.mockClear() })
export const ChooseResumeTime = pause(async (d, u) => {
  await clickBtn(d, u, /^Resume\s*Until I resume$/)
  await clickRole(d, u, 'radio', /^Until a time I choose/)
  await wf(() => expect(d.getByLabelText('Resume at')).toBeVisible())
  await wf(() => expect(d.getByRole('button', { name: /^Resume\s*Until a time I choose$/ })).toBeVisible())
})
export const PauseFails = pause(async (d, u, b) => { await clickBtn(d, u, 'Pause'); await wf(async () => seeText(b, "Couldn't pause the downloads")) }, { parameters: { msw: [failApi('put', '/queue/pause', 500, 'nope')] } })
export const BannerEverythingPaused = banner(pausedAll, async ({ canvas }) => { await seeText(canvas, 'Downloads paused'); await seeRole(canvas, 'button', 'Resume') })
export const BannerSourcesPaused = banner(pausedSources, async ({ canvas }) => {
  await seeText(canvas, /Weeb Central paused until/, 'Asura Scans paused')
  await roleCount(canvas, 'button', 'Resume', 2)
})
export const BannerSeriesAndDiskHold = banner(pausedSeriesAndDisk, async ({ canvas }) => {
  await seeText(canvas, /^Downloads for .+ paused$/, /wait for disk space: 3\.2 GB free, 5 GB wanted/)
  await roleCount(canvas, 'button', 'Resume', 1)
})
export const BannerReadOnly = banner(pausedAll, async ({ canvas }) => { await seeText(canvas, 'Downloads paused'); await noRole(canvas, 'button', 'Resume') }, false)
export const BannerNothingPaused = banner()
