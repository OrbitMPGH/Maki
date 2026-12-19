import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { delay, http, HttpResponse } from 'msw'
import { api, failApi, getHang, getJson, neverResolve, postJson } from '../../.storybook/mocks/api'
import { chaptersFor } from '../../.storybook/mocks/series/fixtures'
import { settingsMsw } from '../../.storybook/mocks/settings'
import { pageConversionIdle, pageConversionOff, pageConversionRunning } from '../../.storybook/mocks/settings/data'
import { estimateFailed, estimateIdle, estimateRunning, keptPreviewHandler, pageConversionRules, pageConversionScope } from '../../.storybook/mocks/settings/pageConversion'
import { bodyOf, clickBtn, clickRole, dialogOf, noRole, noText, openDialog, route, seeRole, seeText, textPlay, type ClickUser, type Scope, type TextMatch } from '../../.storybook/storyHelpers'
import PageConversionWizardPage from './PageConversionWizardPage'

const meta = {
  component: PageConversionWizardPage,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen', ...route('/settings/page-conversion', ['/settings/page-conversion']), msw: settingsMsw() },
} satisfies Meta<typeof PageConversionWizardPage>

export default meta
type Story = StoryObj<typeof meta>
type Ctx = Parameters<NonNullable<Story['play']>>[0]
type StorySettings = {
  format: 'webp' | 'avif' | null; stop: string; pngLossless: boolean
  splitHeight?: number | null; colourFormat?: 'webp' | 'avif' | null; colourStop?: string | null
}

const msw = (...h: Parameters<typeof settingsMsw>) => ({ msw: settingsMsw(...h) })
const settingsHandler = (settings: StorySettings) => getJson('/pageconversion', { ...pageConversionIdle, settings })
const colourAvif: StorySettings = { format: 'webp', stop: 'balanced', pngLossless: true, colourFormat: 'avif', colourStop: 'high' }
const BW_REST = 'Black-and-white pages, Everything else'
const COL_REST = 'Colour pages, Everything else'
const BW_VOL = 'Black-and-white pages, Squeeze volumes harder'
const COL_VOL = 'Colour pages, Squeeze volumes harder'
const PAUSE = 'Pause the running pass?'
const noRules = getJson('/pageconversion/rules', { rules: [] })
const runningStatus = getJson('/pageconversion', pageConversionRunning)
const pastClaimWindow = () => new Promise((r) => setTimeout(r, 600))
const toastsSaying = (text: string) => [...document.querySelectorAll('.maki-toast')].filter((t) => t.textContent?.includes(text))

const chipName = (name: string) => (acc: string) => acc.startsWith(`${name}: `)
const chip = (c: Scope, name: string) => c.getByRole('button', { name: chipName(name) })
const btn = (s: Scope, name: TextMatch) => s.getByRole('button', { name })
const radio = (s: Scope, name: TextMatch) => s.getByRole('radio', { name })
const openChip = async (c: Scope, u: ClickUser, el: HTMLElement, row: string, title?: TextMatch) => {
  await clickBtn(c, u, chipName(row))
  return dialogOf(title, el)
}
const chipStory = (row: string, fn: (d: Scope, ctx: Ctx) => Promise<void>, opts?: { title?: TextMatch; h?: Parameters<typeof settingsMsw> }): Story => ({
  ...(opts?.h ? { parameters: msw(...opts.h) } : {}),
  play: async (ctx) => fn(await openChip(ctx.canvas, ctx.userEvent, ctx.canvasElement, row, opts?.title), ctx),
})
const editBwToWebp = async ({ canvas, userEvent, canvasElement }: Ctx) => {
  const sheet = await openChip(canvas, userEvent, canvasElement, BW_REST)
  await clickRole(sheet, userEvent, 'radio', 'WebP')
  await clickBtn(sheet, userEvent, 'Done')
}

let saved: { settings: StorySettings; rules: Array<Record<string, unknown>> } | null = null
let starts = 0
const recordSave = http.put(api('/pageconversion/plan'), async ({ request }) => {
  saved = (await request.json()) as NonNullable<typeof saved>
  return HttpResponse.json({ ...pageConversionIdle, settings: saved.settings })
})
const recordStart = http.post(api('/pageconversion/start'), () => { starts += 1; return HttpResponse.json(pageConversionRunning) })

const retryStaysPutStory = (method: 'get' | 'post', path: string, okBody: object, extra?: (c: Scope) => Promise<unknown>): Story => {
  let asked = 0
  return {
    parameters: msw(http[method](api(path), async () => (++asked === 1 ? HttpResponse.json({ error: 'No' }, { status: 500 }) : (await delay(60_000), HttpResponse.json(okBody))))),
    beforeEach: () => { asked = 0 },
    play: async ({ canvas, userEvent }) => {
      const retry = await canvas.findByRole('button', { name: 'Retry' })
      await userEvent.click(retry)
      await waitFor(() => expect(retry).toHaveAttribute('data-loading'))
      await expect(retry).toBeInTheDocument()
      if (extra) await extra(canvas)
    },
  }
}

export const Plan: Story = {
  play: async ({ canvas }) => {
    await seeRole(canvas, 'table', 'Conversion plan')
    await seeText(canvas, '1. Leave scraped chapters alone', 'Skipped, left as they are', '2. Squeeze volumes harder', 'Files no rule above matches')
    await expect(chip(canvas, BW_VOL)).toHaveTextContent('WebPBalanced')
    await expect(chip(canvas, COL_VOL)).toHaveTextContent('Same as black-and-white')
    await expect(chip(canvas, BW_REST)).toHaveTextContent('WebPBalanced')
  },
}

export const EstimateInFooter: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await seeText(canvas, '477 files, 77.8 GB now, about 52.9 GB after', /^Likely 51\.1 GB to 54\.7 GB\. Takes about \S.* on this server \(.+ to .+\)\.$/, 'about 50.4 GB after')
    await seeText(await openDialog(canvas, userEvent, 'Details', undefined, canvasElement), 'Passed over', 'Series with their own setting', 'Converted earlier')
  },
}

export const EstimateRunning: Story = {
  parameters: msw(getJson('/pageconversion/estimate', estimateRunning), postJson('/pageconversion/estimate', estimateRunning)),
  play: textPlay('Sampling 14 of 36 files'),
}

export const EstimateFailed: Story = {
  parameters: msw(getJson('/pageconversion/estimate', estimateIdle), postJson('/pageconversion/estimate', estimateFailed)),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await seeText(canvas, 'The estimate did not finish. Open the details to try again.')
    const d = await openDialog(canvas, userEvent, 'Details', undefined, canvasElement)
    await seeText(d, 'The estimate failed')
    await seeRole(d, 'button', 'Try again')
  },
}

export const ColourTargetSheet: Story = chipStory(COL_REST, async (d, { canvas, userEvent }) => {
  await seeRole(d, 'button', /Ashen Crown Regression.*Ch\.12/)
  await expect(radio(d, 'AVIF')).toBeChecked()
  for (const t of [/, 62%$/, 'As WebP', 'As JPEG XL']) await waitFor(() => expect(d.getByText(t)).toBeVisible())
  d.getByRole('slider', { name: 'Quality' }).focus()
  await userEvent.keyboard('{Home}')
  await waitFor(() => expect(d.getByText(/, 27%$/)).toBeVisible())
  await clickBtn(d, userEvent, 'Done')
  await waitFor(() => expect(chip(canvas, COL_REST)).toHaveTextContent('AVIFSmallest'))
}, { title: COL_REST, h: [settingsHandler(colourAvif)] })

export const ColourSameAsBlackAndWhite: Story = chipStory(COL_VOL, async (d, { canvas, userEvent }) => {
  await expect(radio(d, 'Same')).toBeChecked()
  await seeText(d, 'Colour pages are stored like black-and-white pages in this row: WebP, Balanced.')
  await noRole(d, 'slider', 'Quality')
  await clickRole(d, userEvent, 'radio', 'AVIF')
  await seeRole(d, 'slider', 'Quality')
  await clickBtn(d, userEvent, 'Done')
  await waitFor(() => expect(chip(canvas, COL_VOL)).toHaveTextContent('AVIFBalanced'))
}, { title: COL_VOL })

export const BlackAndWhiteSheetUsesGreyPages: Story = chipStory(BW_REST, async (d, { userEvent }) => {
  await seeRole(d, 'button', /Lanterns Over Kasumi/)
  await noRole(d, 'radio', 'Same')
  await expect(await d.findByRole('img', { name: 'Converted page' })).toBeInTheDocument()
  await clickRole(d, userEvent, 'radio', 'Fit')
  await expect(radio(d, 'Fit')).toBeChecked()
})

export const KeptPageSaysWhy: Story = chipStory(BW_REST, async (d) => {
  await seeText(d, 'Converting would not make this page at least 5% smaller, so the pass keeps it as it is.')
}, { h: [keptPreviewHandler('notsmaller')] })

export const NoPagesOfThatKind: Story = chipStory(COL_REST, async (d) => {
  await seeText(d, 'Maki found no colour pages in the files this row converts. Pick a page from your library to see the target on.')
  await seeRole(d, 'button', 'Pick another page')
}, { h: [postJson('/pageconversion/samples/row', { samples: [] })] })

export const EditRuleConditions: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await clickBtn(canvas, userEvent, 'Edit rule 2')
    await expect(canvas.getByRole('textbox', { name: 'Name of rule 2' })).toHaveValue('Squeeze volumes harder')
    await clickBtn(canvas, userEvent, 'Add condition to rule 2')
    await clickRole(bodyOf(canvasElement), userEvent, 'menuitem', 'Series type')
    await seeRole(canvas, 'combobox', 'Series type')
    await clickRole(canvas, userEvent, 'radio', 'Skipped')
    await waitFor(() => expect(canvas.queryByRole('button', { name: chipName(BW_VOL) })).toBeNull())
    await expect(canvas.getAllByText('Skipped, left as they are')).toHaveLength(2)
  },
}

export const AddRuleFromTemplate: Story = {
  parameters: msw(noRules),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await seeText(canvas, 'Every file')
    await clickBtn(canvas, userEvent, 'Start from a template')
    await clickRole(bodyOf(canvasElement), userEvent, 'menuitem', /Keep scanlator releases exact/)
    await seeText(canvas, '1. Keep scanlator releases exact', 'Files no rule above matches')
    await expect(chip(canvas, 'Black-and-white pages, Keep scanlator releases exact')).toHaveTextContent('Lossless')
  },
}

export const SaveOnly: Story = {
  parameters: msw(recordSave),
  play: async ({ canvas, canvasElement, userEvent }) => {
    saved = null
    const saveOnly = await canvas.findByRole('button', { name: 'Save only' })
    await expect(saveOnly).toBeDisabled()
    await expect(saveOnly.closest('[data-tip]')).toHaveAttribute('data-tip', 'Nothing has changed yet')
    const d = await openChip(canvas, userEvent, canvasElement, COL_REST)
    await clickRole(d, userEvent, 'radio', /^AVIF/)
    await clickBtn(d, userEvent, 'Done')
    await expect(btn(canvas, 'Save only')).toBeEnabled()
    await clickBtn(canvas, userEvent, 'Save only')
    await seeText(bodyOf(canvasElement), 'Saved')
    expect(saved!.settings).toMatchObject({ format: 'webp', stop: 'balanced', colourFormat: 'avif', colourStop: 'balanced' })
    expect(saved!.rules.map((r) => r.name)).toEqual(pageConversionRules.rules.map((r) => r.name))
    expect(saved!.rules[0]).toMatchObject({ id: 1 })
  },
}

export const SaveOnlyFollowsWhatWouldSave: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const pickColour = async (format: string) => {
      const d = await openChip(canvas, userEvent, canvasElement, COL_REST)
      await clickRole(d, userEvent, 'radio', format)
      await clickBtn(d, userEvent, 'Done')
      await waitFor(() => expect(bodyOf(canvasElement).queryByRole('dialog')).toBeNull())
    }
    await expect(await canvas.findByRole('button', { name: 'Save only' })).toBeDisabled()
    await pickColour('WebP')
    await expect(btn(canvas, 'Save only')).toBeDisabled()
    await pickColour('AVIF')
    await expect(btn(canvas, 'Save only')).toBeEnabled()
    await pickColour('Same')
    await expect(btn(canvas, 'Save only')).toBeDisabled()
    await expect(btn(canvas, 'Save and start')).toBeEnabled()
  },
}

export const NeverSetUp: Story = { parameters: msw(noRules, getJson('/pageconversion', { ...pageConversionOff, jpegXlAvailable: true })) }

export const FirstSwitchOnRecommends: Story = {
  parameters: msw(noRules, getJson('/pageconversion', { ...pageConversionOff, jpegXlAvailable: false })),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await clickRole(canvas, userEvent, 'switch', 'Convert pages')
    await waitFor(() => expect(chip(canvas, BW_REST)).toHaveTextContent('AVIFCompact'))
    await expect(chip(canvas, COL_REST)).toHaveTextContent('AVIFHigh')
    await expect(btn(canvas, /^Only in Maki/)).toHaveAttribute('aria-pressed', 'true')
    await clickBtn(canvas, userEvent, /^Also in apps like Mihon/)
    await waitFor(() => expect(btn(canvas, /^Also in apps like Mihon/)).toHaveAttribute('aria-pressed', 'true'))
    await expect(btn(canvas, /^Only in Maki/)).toHaveAttribute('aria-pressed', 'false')
    await clickBtn(canvas, userEvent, /^Also in KOReader/)
    await expect(chip(canvas, BW_REST)).toHaveTextContent('WebPCompact')
    await expect(chip(canvas, COL_REST)).toHaveTextContent('WebPHigh')
    const d = await openChip(canvas, userEvent, canvasElement, COL_REST)
    await expect(radio(d, /^WebP.*recommended$/)).toBeChecked()
    await seeText(d, 'Recommended when KOReader or an e-reader reads your library.')
    await clickRole(d, userEvent, 'radio', 'AVIF')
    await noText(d, 'Recommended when KOReader or an e-reader reads your library.')
    await clickBtn(d, userEvent, 'Done')
    await expect(btn(canvas, /^Also in KOReader/)).toHaveAttribute('aria-pressed', 'false')
  },
}

export const ConversionOff: Story = {
  parameters: msw(recordSave),
  play: async ({ canvas, canvasElement, userEvent }) => {
    saved = null
    await clickRole(canvas, userEvent, 'switch', 'Convert pages')
    await noRole(canvas, 'table', 'Conversion plan')
    await seeText(canvas, 'Conversion is off. Files converted earlier stay as they are.')
    await noRole(canvas, 'button', 'Save and start')
    await noRole(canvas, 'button', 'Save only')
    await clickBtn(canvas, userEvent, 'Save')
    await seeText(bodyOf(canvasElement), 'Saved')
    expect(saved!.settings.format).toBeNull()
  },
}

export const SaveWhilePassRunsAsksFirst: Story = {
  parameters: msw(runningStatus, recordStart),
  play: async (ctx) => {
    starts = 0
    await editBwToWebp(ctx)
    await clickBtn(await openDialog(ctx.canvas, ctx.userEvent, 'Save and start', PAUSE, ctx.canvasElement), ctx.userEvent, 'Restart')
    await waitFor(() => expect(starts).toBe(1))
  },
}

export const PauseQuestionExplainsTheChoices: Story = {
  parameters: msw(runningStatus),
  play: async (ctx) => {
    await editBwToWebp(ctx)
    await seeText(
      await openDialog(ctx.canvas, ctx.userEvent, 'Save only', PAUSE, ctx.canvasElement),
      /^Save and pause saves the new plan and leaves the pass paused until you resume it in Settings\./,
      /Restart saves it and runs the pass again under the new plan\.$/,
    )
  },
}

export const TurnOffWhilePassRuns: Story = {
  parameters: msw(runningStatus, recordSave, recordStart),
  play: async ({ canvas, canvasElement, userEvent }) => {
    saved = null
    starts = 0
    await clickRole(canvas, userEvent, 'switch', 'Convert pages')
    const d = await openDialog(canvas, userEvent, 'Save', PAUSE, canvasElement)
    await seeText(d, 'Saving turns conversion off, so the pass stays paused. Files already converted stay converted.')
    await noRole(d, 'button', 'Restart')
    await clickBtn(d, userEvent, 'Save and pause')
    await seeText(bodyOf(canvasElement), 'Saved')
    expect(saved!.settings.format).toBeNull()
    expect(starts).toBe(0)
  },
}

export const SaveFailsKeepsTheQuestion: Story = {
  parameters: msw(runningStatus, failApi('put', '/pageconversion/plan', 500, 'The plan could not be written'), recordStart),
  play: async (ctx) => {
    starts = 0
    await editBwToWebp(ctx)
    const d = await openDialog(ctx.canvas, ctx.userEvent, 'Save and start', PAUSE, ctx.canvasElement)
    await clickBtn(d, ctx.userEvent, 'Restart')
    await seeText(bodyOf(ctx.canvasElement), 'The plan could not be written')
    await expect(btn(d, 'Restart')).toBeEnabled()
    expect(starts).toBe(0)
  },
}

export const CountsFail: Story = {
  parameters: msw(failApi('post', '/pageconversion/scope', 500, 'No')),
  play: async ({ canvas }) => {
    await seeText(canvas, 'The counts could not be loaded. The rules still save as you wrote them.')
    await seeRole(canvas, 'button', 'Retry')
  },
}

export const CountsRetryStaysPut: Story = retryStaysPutStory('post', '/pageconversion/scope', pageConversionScope)
export const RulesRetryKeepsThePlan: Story = retryStaysPutStory('get', '/pageconversion/rules', { rules: [] }, (c) => seeText(c, 'Every file'))

export const RulesFailToLoad: Story = {
  parameters: msw(failApi('get', '/pageconversion/rules', 500, 'The rules table is locked')),
  play: async ({ canvas }) => {
    await seeText(canvas, 'Saved rules could not be loaded; saving will replace them.', 'Every file')
    await seeRole(canvas, 'button', 'Retry')
    await expect(btn(canvas, 'Save only')).toBeEnabled()
    await pastClaimWindow()
    await expect(toastsSaying('The rules table is locked')).toHaveLength(0)
  },
}

let statusAsked = 0
export const StatusFailsToLoad: Story = {
  parameters: msw(http.get(api('/pageconversion'), () => (++statusAsked === 1 ? HttpResponse.json({ error: 'Page conversion is unavailable' }, { status: 500 }) : HttpResponse.json(pageConversionIdle)))),
  beforeEach: () => { statusAsked = 0 },
  play: async ({ canvas, userEvent }) => {
    await seeText(canvas, "Couldn't load page conversion")
    await pastClaimWindow()
    await expect(toastsSaying('Page conversion is unavailable')).toHaveLength(0)
    await clickBtn(canvas, userEvent, 'Retry')
    await seeRole(canvas, 'table', 'Conversion plan')
    expect(statusAsked).toBe(2)
  },
}

export const RulesFailWhileThePageLoads: Story = {
  parameters: msw(failApi('get', '/pageconversion/rules', 500, 'Rules unreadable'), getHang('/pageconversion')),
  play: async () => { await waitFor(() => expect(toastsSaying('Rules unreadable')).toHaveLength(1)) },
}

export const SlowCounts: Story = {
  parameters: msw(http.post(api('/pageconversion/scope'), async () => { await delay(60_000); return HttpResponse.json(pageConversionScope) })),
  play: async ({ canvas }) => { await expect((await canvas.findAllByText('Counting files')).length).toBeGreaterThan(0) },
}

export const CustomTargets: Story = {
  parameters: msw(settingsHandler(colourAvif)),
  play: async ({ canvas }) => {
    await seeText(canvas, 'The targets for files no rule covers match none of these places; picking one replaces them.')
    for (const name of [/^Only in Maki/, /^Also in apps like Mihon/, /^Also in KOReader/]) await expect(btn(canvas, name)).toHaveAttribute('aria-pressed', 'false')
    await noText(canvas, 'Sets the targets for files no rule covers.')
  },
}

export const SheetHoldsTheCompareHeight: Story = chipStory(BW_REST, async (d) => {
  expect((await d.findByLabelText('Loading the page')).getBoundingClientRect().height).toBeGreaterThanOrEqual(320)
}, { h: [http.post(api('/pageconversion/samples/row'), neverResolve)] })

export const PickWhileRowPagesLoad: Story = chipStory(BW_REST, async (sheet, { canvasElement, userEvent }) => {
  await sheet.findByLabelText('Loading the page')
  const picker = await openDialog(sheet, userEvent, 'Pick another page', 'Pick another page', canvasElement)
  await clickBtn(picker, userEvent, 'Starlit Ferry')
  await clickBtn(picker, userEvent, /Ch\. ?1\b/)
  await clickBtn(picker, userEvent, 'Compare this page')
  await waitFor(() => expect(bodyOf(canvasElement).queryByRole('dialog', { name: 'Pick another page' })).toBeNull())
  await waitFor(() => expect(canvasElement.ownerDocument.querySelector('.pc-compare-skeleton')).toBeNull())
}, {
  h: [
    http.post(api('/pageconversion/samples/row'), neverResolve),
    getJson('/series', [{ id: 1, title: 'Starlit Ferry', displayTitle: 'Starlit Ferry', sortTitle: 'Starlit Ferry' }]),
    getJson('/chapter', chaptersFor(1, { limit: 3, trailingMissing: 0 })),
  ],
})

let rowSamplesAsked = 0
export const RowPagesFailToLoad: Story = {
  ...chipStory(BW_REST, async (sheet, { userEvent }) => {
    const title = await sheet.findByText("Couldn't load the pages for this row. Pick a page from your library instead.")
    await noText(sheet, /^Maki found no /)
    await clickBtn(within(title.closest('[role="alert"]') as HTMLElement), userEvent, 'Retry')
    await waitFor(() => expect(rowSamplesAsked).toBe(2))
  }, { h: [http.post(api('/pageconversion/samples/row'), () => (++rowSamplesAsked, HttpResponse.json({ error: 'The sample index is busy' }, { status: 500 })))] }),
  beforeEach: () => { rowSamplesAsked = 0 },
}
