import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import type { HttpHandler } from 'msw'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { getFail, getHang, getJson, spyJson } from '../../../.storybook/mocks/api'
import { pageConversionIdle, pageConversionOff, pageConversionRunning } from '../../../.storybook/mocks/settings/data'
import {
  bodyOf, calledWith, clickRole, isDisabled, isEnabled, noRole, seeRole, seeText, textPlay, withMaxWidth,
} from '../../../.storybook/storyHelpers'
import { PageConversionSection } from './PageConversionSection'

const meta = {
  component: PageConversionSection,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: settingsMsw() },
  decorators: [withMaxWidth(860)],
} satisfies Meta<typeof PageConversionSection>

export default meta
type Story = StoryObj<typeof meta>
type PlayCtx = Parameters<NonNullable<Story['play']>>[0]

const pc = (play: (ctx: PlayCtx) => Promise<unknown>, ...h: HttpHandler[]): Story => ({
  ...(h.length ? { parameters: { msw: settingsMsw(...h) } } : {}),
  play: async (ctx) => { await play(ctx) },
})
const paused = (hold: string) => getJson('/pageconversion', {
  ...pageConversionRunning, pass: { ...pageConversionRunning.pass, state: 'paused', hold, currentFile: null },
})

export const AfterAPass = pc(async ({ canvas }) => {
  await seeText(
    canvas, 'WebP, Balanced, 2 rules', '1 series has its own setting in its menu.', 'PNG pages are kept lossless.',
    /412 files converted so far/, /wait in the upgrade trash for 14 days/,
  )
  await expect(canvas.getByRole('link', { name: 'Change settings' })).toHaveAttribute('href', '/settings/page-conversion')
  await noRole(canvas, 'radio')
  await isEnabled(canvas, 'button', 'Convert library')
})

const onParallelSave = fn()
export const PagesConvertedAtOnce: Story = {
  ...pc(async ({ canvas, canvasElement, userEvent }) => {
    const select = await canvas.findByLabelText('Pages converted at once', { selector: 'input' })
    await waitFor(() => expect(select).toHaveValue('Automatic (4)'))
    await userEvent.click(select)
    const body = bodyOf(canvasElement)
    await expect(await body.findByRole('option', { name: '16' })).toBeInTheDocument()
    await clickRole(body, userEvent, 'option', '8')
    await calledWith(onParallelSave, { limit: 8 })
    await waitFor(() => expect(select).toHaveValue('8'))
  }, spyJson(
    'put', '/pageconversion/parallel',
    (b: { limit: number | null }) => onParallelSave(b),
    (b) => ({ ...pageConversionIdle, parallel: { ...pageConversionIdle.parallel, limit: b.limit } }),
  )),
  beforeEach: () => onParallelSave.mockClear(),
}

export const Off = pc(async ({ canvas }) => {
  await seeText(canvas, 'Off', /Choose a format to convert them/)
  await expect(canvas.getByRole('link', { name: 'Set up conversion' })).toHaveAttribute('href', '/settings/page-conversion')
  await noRole(canvas, 'link', 'Change settings')
  await isDisabled(canvas, 'button', 'Convert library')
}, getJson('/pageconversion', pageConversionOff))
export const Running = pc(async ({ canvas }) => {
  await seeRole(canvas, 'button', 'Pause')
  await seeText(canvas, 'Lanterns Over Kasumi (2021)/Lanterns Over Kasumi - c040.cbz', 'AVIF, High')
}, getJson('/pageconversion', pageConversionRunning))
export const PausedForDisk = pc(async ({ canvas }) => {
  await seeText(canvas, /less than 1 GB free/)
  await isEnabled(canvas, 'button', 'Resume')
}, paused('lowDisk'))
export const PausedForSettingsChange = pc(
  textPlay(/Paused because the settings changed\. Restart the pass to use them\./),
  paused('settingsChanged'),
)
export const Loading = pc(async ({ canvas }) => {
  await seeRole(canvas, 'heading', 'Page conversion')
  await noRole(canvas, 'link', /Change settings|Set up conversion/)
}, getHang('/pageconversion'))
export const LoadFailed = pc(async ({ canvas }) => {
  await seeText(canvas, "Couldn't load page conversion")
  await seeRole(canvas, 'button', 'Retry')
}, getFail('/pageconversion'))
