import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { delay, http, HttpResponse } from 'msw'
import { api } from '../../.storybook/mocks/api'
import { chaptersFor } from '../../.storybook/mocks/series/fixtures'
import { settingsMsw } from '../../.storybook/mocks/settings'
import { pageConversionIdle, pageConversionOff, pageConversionRunning } from '../../.storybook/mocks/settings/data'
import {
  estimateFailed,
  estimateIdle,
  estimateRunning,
  keptPreviewHandler,
  pageConversionRules,
  pageConversionScope,
} from '../../.storybook/mocks/settings/pageConversion'
import PageConversionWizardPage from './PageConversionWizardPage'

const meta = {
  component: PageConversionWizardPage,
  tags: ['ai-generated'],
  parameters: {
    layout: 'fullscreen',
    router: { path: '/settings/page-conversion', initialEntries: ['/settings/page-conversion'] },
    msw: settingsMsw(),
  },
} satisfies Meta<typeof PageConversionWizardPage>

export default meta
type Story = StoryObj<typeof meta>

type StorySettings = {
  format: 'webp' | 'avif' | null
  stop: string
  pngLossless: boolean
  splitHeight?: number | null
  colourFormat?: 'webp' | 'avif' | null
  colourStop?: string | null
}

const settingsHandler = (settings: StorySettings) =>
  http.get(api('/pageconversion'), () => HttpResponse.json({ ...pageConversionIdle, settings }))

/** WebP Balanced for black-and-white pages, AVIF High for colour ones. */
const colourAvif: StorySettings = { format: 'webp', stop: 'balanced', pngLossless: true, colourFormat: 'avif', colourStop: 'high' }

const body = (canvasElement: HTMLElement) => within(canvasElement.ownerDocument.body)

/** A target chip by its row and kind; its name goes on with the target it shows. */
const chipName = (name: string) => (accessibleName: string) => accessibleName.startsWith(`${name}: `)
const chip = (canvas: ReturnType<typeof within>, name: string) => canvas.getByRole('button', { name: chipName(name) })

const noRules = http.get(api('/pageconversion/rules'), () => HttpResponse.json({ rules: [] }))

let saved: { settings: StorySettings; rules: Array<Record<string, unknown>> } | null = null
let starts = 0

const recordSave = http.put(api('/pageconversion/plan'), async ({ request }) => {
  saved = (await request.json()) as NonNullable<typeof saved>
  return HttpResponse.json({ ...pageConversionIdle, settings: saved.settings })
})

const recordStart = http.post(api('/pageconversion/start'), () => {
  starts += 1
  return HttpResponse.json(pageConversionRunning)
})

export const Plan: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('table', { name: 'Conversion plan' })).toBeVisible()
    await expect(canvas.getByText('1. Leave scraped chapters alone')).toBeVisible()
    await expect(canvas.getByText('Skipped, left as they are')).toBeVisible()
    await expect(canvas.getByText('2. Squeeze volumes harder')).toBeVisible()
    await expect(chip(canvas, 'Black-and-white pages, Squeeze volumes harder')).toHaveTextContent('WebPBalanced')
    await expect(chip(canvas, 'Colour pages, Squeeze volumes harder')).toHaveTextContent('Same as black-and-white')
    await expect(chip(canvas, 'Black-and-white pages, Everything else')).toHaveTextContent('WebPBalanced')
    await expect(canvas.getByText('Files no rule above matches')).toBeVisible()
  },
}

export const EstimateInFooter: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await expect(await canvas.findByText('477 files, 77.8 GB now, about 52.9 GB after')).toBeVisible()
    await expect(canvas.getByText(/^Likely 51\.1 GB to 54\.7 GB\. Takes about \S.* on this server \(.+ to .+\)\.$/)).toBeVisible()
    await expect(canvas.getByText('about 50.4 GB after')).toBeVisible()

    await userEvent.click(canvas.getByRole('button', { name: 'Details' }))
    const dialog = within(await body(canvasElement).findByRole('dialog'))
    await expect(dialog.getByText('Passed over')).toBeVisible()
    await expect(dialog.getByText('Series with their own setting')).toBeVisible()
    await expect(dialog.getByText('Converted earlier')).toBeVisible()
  },
}

export const EstimateRunning: Story = {
  parameters: {
    msw: settingsMsw(
      http.get(api('/pageconversion/estimate'), () => HttpResponse.json(estimateRunning)),
      http.post(api('/pageconversion/estimate'), () => HttpResponse.json(estimateRunning)),
    ),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Sampling 14 of 36 files')).toBeVisible()
  },
}

export const EstimateFailed: Story = {
  parameters: {
    msw: settingsMsw(
      http.get(api('/pageconversion/estimate'), () => HttpResponse.json(estimateIdle)),
      http.post(api('/pageconversion/estimate'), () => HttpResponse.json(estimateFailed)),
    ),
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await expect(
      await canvas.findByText('The estimate did not finish. Open the details to try again.'),
    ).toBeVisible()
    await userEvent.click(canvas.getByRole('button', { name: 'Details' }))
    const dialog = within(await body(canvasElement).findByRole('dialog'))
    await expect(dialog.getByText('The estimate failed')).toBeVisible()
    await expect(dialog.getByRole('button', { name: 'Try again' })).toBeVisible()
  },
}

export const ColourTargetSheet: Story = {
  parameters: { msw: settingsMsw(settingsHandler(colourAvif)) },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: chipName('Colour pages, Everything else') }))
    const dialog = within(await body(canvasElement).findByRole('dialog', { name: 'Colour pages, Everything else' }))
    await expect(await dialog.findByRole('button', { name: /Ashen Crown Regression.*Ch\.12/ })).toBeVisible()
    await expect(dialog.getByRole('radio', { name: 'AVIF' })).toBeChecked()
    await waitFor(() => expect(dialog.getByText(/, 62%$/)).toBeVisible())
    await waitFor(() => expect(dialog.getByText('As WebP')).toBeVisible())
    await waitFor(() => expect(dialog.getByText('As JPEG XL')).toBeVisible())

    dialog.getByRole('slider', { name: 'Quality' }).focus()
    await userEvent.keyboard('{Home}')
    await waitFor(() => expect(dialog.getByText(/, 27%$/)).toBeVisible())

    await userEvent.click(dialog.getByRole('button', { name: 'Done' }))
    await waitFor(() => expect(chip(canvas, 'Colour pages, Everything else')).toHaveTextContent('AVIFSmallest'))
  },
}

export const ColourSameAsBlackAndWhite: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: chipName('Colour pages, Squeeze volumes harder') }))
    const dialog = within(await body(canvasElement).findByRole('dialog', { name: 'Colour pages, Squeeze volumes harder' }))
    await expect(dialog.getByRole('radio', { name: 'Same' })).toBeChecked()
    await expect(
      dialog.getByText('Colour pages are stored like black-and-white pages in this row: WebP, Balanced.'),
    ).toBeVisible()
    await expect(dialog.queryByRole('slider', { name: 'Quality' })).toBeNull()

    await userEvent.click(dialog.getByRole('radio', { name: 'AVIF' }))
    await expect(await dialog.findByRole('slider', { name: 'Quality' })).toBeVisible()
    await userEvent.click(dialog.getByRole('button', { name: 'Done' }))
    await waitFor(() => expect(chip(canvas, 'Colour pages, Squeeze volumes harder')).toHaveTextContent('AVIFBalanced'))
  },
}

export const BlackAndWhiteSheetUsesGreyPages: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: chipName('Black-and-white pages, Everything else') }))
    const dialog = within(await body(canvasElement).findByRole('dialog'))
    await expect(await dialog.findByRole('button', { name: /Lanterns Over Kasumi/ })).toBeVisible()
    await expect(dialog.queryByRole('radio', { name: 'Same' })).toBeNull()
    await expect(await dialog.findByRole('img', { name: 'Converted page' })).toBeInTheDocument()

    await userEvent.click(dialog.getByRole('radio', { name: 'Fit' }))
    await expect(dialog.getByRole('radio', { name: 'Fit' })).toBeChecked()
  },
}

export const KeptPageSaysWhy: Story = {
  parameters: { msw: settingsMsw(keptPreviewHandler('notsmaller')) },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: chipName('Black-and-white pages, Everything else') }))
    const dialog = within(await body(canvasElement).findByRole('dialog'))
    await expect(
      await dialog.findByText('Converting would not make this page at least 5% smaller, so the pass keeps it as it is.'),
    ).toBeVisible()
  },
}

export const NoPagesOfThatKind: Story = {
  parameters: {
    msw: settingsMsw(http.post(api('/pageconversion/samples/row'), () => HttpResponse.json({ samples: [] }))),
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: chipName('Colour pages, Everything else') }))
    const dialog = within(await body(canvasElement).findByRole('dialog'))
    await expect(
      await dialog.findByText(
        'Maki found no colour pages in the files this row converts. Pick a page from your library to see the target on.',
      ),
    ).toBeVisible()
    await expect(dialog.getByRole('button', { name: 'Pick another page' })).toBeVisible()
  },
}

export const EditRuleConditions: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Edit rule 2' }))
    await expect(canvas.getByRole('textbox', { name: 'Name of rule 2' })).toHaveValue('Squeeze volumes harder')
    await userEvent.click(canvas.getByRole('button', { name: 'Add condition to rule 2' }))
    await userEvent.click(await body(canvasElement).findByRole('menuitem', { name: 'Series type' }))
    await expect(await canvas.findByRole('combobox', { name: 'Series type' })).toBeVisible()

    await userEvent.click(canvas.getByRole('radio', { name: 'Skipped' }))
    await waitFor(() => expect(canvas.queryByRole('button', { name: chipName('Black-and-white pages, Squeeze volumes harder') })).toBeNull())
    await expect(canvas.getAllByText('Skipped, left as they are')).toHaveLength(2)
  },
}

export const AddRuleFromTemplate: Story = {
  parameters: { msw: settingsMsw(noRules) },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await expect(await canvas.findByText('Every file')).toBeVisible()
    await userEvent.click(canvas.getByRole('button', { name: 'Start from a template' }))
    await userEvent.click(await body(canvasElement).findByRole('menuitem', { name: /Keep scanlator releases exact/ }))
    await expect(await canvas.findByText('1. Keep scanlator releases exact')).toBeVisible()
    await expect(chip(canvas, 'Black-and-white pages, Keep scanlator releases exact')).toHaveTextContent('Lossless')
    await expect(canvas.getByText('Files no rule above matches')).toBeVisible()
  },
}

export const SaveOnly: Story = {
  parameters: { msw: settingsMsw(recordSave) },
  play: async ({ canvas, canvasElement, userEvent }) => {
    saved = null
    // Nothing to save until the plan differs from the saved one.
    const saveOnly = await canvas.findByRole('button', { name: 'Save only' })
    await expect(saveOnly).toBeDisabled()
    await expect(saveOnly.closest('[data-tip]')).toHaveAttribute('data-tip', 'Nothing has changed yet')
    await userEvent.click(await canvas.findByRole('button', { name: chipName('Colour pages, Everything else') }))
    const dialog = within(await body(canvasElement).findByRole('dialog'))
    await userEvent.click(dialog.getByRole('radio', { name: /^AVIF/ }))
    await userEvent.click(dialog.getByRole('button', { name: 'Done' }))

    await expect(canvas.getByRole('button', { name: 'Save only' })).toBeEnabled()
    await userEvent.click(canvas.getByRole('button', { name: 'Save only' }))
    await expect(await body(canvasElement).findByText('Saved')).toBeVisible()
    expect(saved!.settings).toMatchObject({ format: 'webp', stop: 'balanced', colourFormat: 'avif', colourStop: 'balanced' })
    expect(saved!.rules.map((r) => r.name)).toEqual(pageConversionRules.rules.map((r) => r.name))
    expect(saved!.rules[0]).toMatchObject({ id: 1 })
  },
}

/** A colour target equal to black-and-white saves nothing new, and going back to the saved plan disables Save only again. */
export const SaveOnlyFollowsWhatWouldSave: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const pickColour = async (format: string) => {
      await userEvent.click(await canvas.findByRole('button', { name: chipName('Colour pages, Everything else') }))
      const dialog = within(await body(canvasElement).findByRole('dialog'))
      await userEvent.click(dialog.getByRole('radio', { name: format }))
      await userEvent.click(dialog.getByRole('button', { name: 'Done' }))
      await waitFor(() => expect(body(canvasElement).queryByRole('dialog')).toBeNull())
    }
    await expect(await canvas.findByRole('button', { name: 'Save only' })).toBeDisabled()
    await pickColour('WebP')
    await expect(canvas.getByRole('button', { name: 'Save only' })).toBeDisabled()
    await pickColour('AVIF')
    await expect(canvas.getByRole('button', { name: 'Save only' })).toBeEnabled()
    await pickColour('Same')
    await expect(canvas.getByRole('button', { name: 'Save only' })).toBeDisabled()
    await expect(canvas.getByRole('button', { name: 'Save and start' })).toBeEnabled()
  },
}

/** Never set up. Switching on fills in the recommendation for where the library is read. */
export const NeverSetUp: Story = {
  parameters: {
    msw: settingsMsw(
      noRules,
      http.get(api('/pageconversion'), () => HttpResponse.json({ ...pageConversionOff, jpegXlAvailable: true })),
    ),
  },
}

/** Never set up, on a server without libjxl so the colour pick does not depend on the test browser. */
export const FirstSwitchOnRecommends: Story = {
  parameters: {
    msw: settingsMsw(
      noRules,
      http.get(api('/pageconversion'), () => HttpResponse.json({ ...pageConversionOff, jpegXlAvailable: false })),
    ),
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('switch', { name: 'Convert pages' }))
    // Seeding waits for the browser's JPEG XL probe when it has not answered yet.
    await waitFor(() => expect(chip(canvas, 'Black-and-white pages, Everything else')).toHaveTextContent('AVIFCompact'))
    await expect(chip(canvas, 'Colour pages, Everything else')).toHaveTextContent('AVIFHigh')
    await expect(canvas.getByRole('button', { name: /^Only in Maki/ })).toHaveAttribute('aria-pressed', 'true')

    // Without JPEG XL the apps pick has the same targets as Maki, and stays the one selected.
    await userEvent.click(canvas.getByRole('button', { name: /^Also in apps like Mihon/ }))
    await waitFor(() => expect(canvas.getByRole('button', { name: /^Also in apps like Mihon/ })).toHaveAttribute('aria-pressed', 'true'))
    await expect(canvas.getByRole('button', { name: /^Only in Maki/ })).toHaveAttribute('aria-pressed', 'false')

    await userEvent.click(canvas.getByRole('button', { name: /^Also in KOReader/ }))
    await expect(chip(canvas, 'Black-and-white pages, Everything else')).toHaveTextContent('WebPCompact')
    await expect(chip(canvas, 'Colour pages, Everything else')).toHaveTextContent('WebPHigh')

    await userEvent.click(chip(canvas, 'Colour pages, Everything else'))
    const dialog = within(await body(canvasElement).findByRole('dialog'))
    await expect(dialog.getByRole('radio', { name: /^WebP.*recommended$/ })).toBeChecked()
    await expect(dialog.getByText('Recommended when KOReader or an e-reader reads your library.')).toBeVisible()
    await userEvent.click(dialog.getByRole('radio', { name: 'AVIF' }))
    await expect(dialog.queryByText('Recommended when KOReader or an e-reader reads your library.')).toBeNull()
    await userEvent.click(dialog.getByRole('button', { name: 'Done' }))
    await expect(canvas.getByRole('button', { name: /^Also in KOReader/ })).toHaveAttribute('aria-pressed', 'false')
  },
}

export const ConversionOff: Story = {
  parameters: { msw: settingsMsw(recordSave) },
  play: async ({ canvas, canvasElement, userEvent }) => {
    saved = null
    await userEvent.click(await canvas.findByRole('switch', { name: 'Convert pages' }))
    await expect(canvas.queryByRole('table', { name: 'Conversion plan' })).toBeNull()
    await expect(canvas.getByText('Conversion is off. Files converted earlier stay as they are.')).toBeVisible()
    await expect(canvas.queryByRole('button', { name: 'Save and start' })).toBeNull()
    // With nothing to start beside it, the button just saves.
    await expect(canvas.queryByRole('button', { name: 'Save only' })).toBeNull()

    await userEvent.click(canvas.getByRole('button', { name: 'Save' }))
    await expect(await body(canvasElement).findByText('Saved')).toBeVisible()
    expect(saved!.settings.format).toBeNull()
  },
}

export const SaveWhilePassRunsAsksFirst: Story = {
  parameters: {
    msw: settingsMsw(http.get(api('/pageconversion'), () => HttpResponse.json(pageConversionRunning)), recordStart),
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    starts = 0
    await userEvent.click(await canvas.findByRole('button', { name: chipName('Black-and-white pages, Everything else') }))
    const sheet = within(await body(canvasElement).findByRole('dialog'))
    await userEvent.click(sheet.getByRole('radio', { name: 'WebP' }))
    await userEvent.click(sheet.getByRole('button', { name: 'Done' }))

    await userEvent.click(canvas.getByRole('button', { name: 'Save and start' }))
    const dialog = within(await body(canvasElement).findByRole('dialog', { name: 'Pause the running pass?' }))
    await userEvent.click(dialog.getByRole('button', { name: 'Restart' }))
    await waitFor(() => expect(starts).toBe(1))
  },
}

/** The question says what each of its answers does to the running pass. */
export const PauseQuestionExplainsTheChoices: Story = {
  parameters: { msw: settingsMsw(http.get(api('/pageconversion'), () => HttpResponse.json(pageConversionRunning))) },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: chipName('Black-and-white pages, Everything else') }))
    const sheet = within(await body(canvasElement).findByRole('dialog'))
    await userEvent.click(sheet.getByRole('radio', { name: 'WebP' }))
    await userEvent.click(sheet.getByRole('button', { name: 'Done' }))

    await userEvent.click(canvas.getByRole('button', { name: 'Save only' }))
    const dialog = within(await body(canvasElement).findByRole('dialog', { name: 'Pause the running pass?' }))
    await expect(dialog.getByText(/^Save and pause saves the new plan and leaves the pass paused until you resume it in Settings\./)).toBeVisible()
    await expect(dialog.getByText(/Restart saves it and runs the pass again under the new plan\.$/)).toBeVisible()
  },
}

/** Turning conversion off while a pass runs leaves nothing to restart, so the question offers only pausing. */
export const TurnOffWhilePassRuns: Story = {
  parameters: {
    msw: settingsMsw(http.get(api('/pageconversion'), () => HttpResponse.json(pageConversionRunning)), recordSave, recordStart),
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    saved = null
    starts = 0
    await userEvent.click(await canvas.findByRole('switch', { name: 'Convert pages' }))
    await userEvent.click(canvas.getByRole('button', { name: 'Save' }))
    const dialog = within(await body(canvasElement).findByRole('dialog', { name: 'Pause the running pass?' }))
    await expect(dialog.getByText('Saving turns conversion off, so the pass stays paused. Files already converted stay converted.')).toBeVisible()
    await expect(dialog.queryByRole('button', { name: 'Restart' })).toBeNull()
    await userEvent.click(dialog.getByRole('button', { name: 'Save and pause' }))
    await expect(await body(canvasElement).findByText('Saved')).toBeVisible()
    expect(saved!.settings.format).toBeNull()
    expect(starts).toBe(0)
  },
}

export const SaveFailsKeepsTheQuestion: Story = {
  parameters: {
    msw: settingsMsw(
      http.get(api('/pageconversion'), () => HttpResponse.json(pageConversionRunning)),
      http.put(api('/pageconversion/plan'), () => HttpResponse.json({ error: 'The plan could not be written' }, { status: 500 })),
      recordStart,
    ),
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    starts = 0
    await userEvent.click(await canvas.findByRole('button', { name: chipName('Black-and-white pages, Everything else') }))
    const sheet = within(await body(canvasElement).findByRole('dialog'))
    await userEvent.click(sheet.getByRole('radio', { name: 'WebP' }))
    await userEvent.click(sheet.getByRole('button', { name: 'Done' }))

    await userEvent.click(canvas.getByRole('button', { name: 'Save and start' }))
    const dialog = within(await body(canvasElement).findByRole('dialog', { name: 'Pause the running pass?' }))
    await userEvent.click(dialog.getByRole('button', { name: 'Restart' }))
    await expect(await body(canvasElement).findByText('The plan could not be written')).toBeVisible()
    // Nothing was saved, so nothing started, and the choice is still on screen to try again.
    await expect(dialog.getByRole('button', { name: 'Restart' })).toBeEnabled()
    expect(starts).toBe(0)
  },
}

export const CountsFail: Story = {
  parameters: {
    msw: settingsMsw(http.post(api('/pageconversion/scope'), () => HttpResponse.json({ error: 'No' }, { status: 500 }))),
  },
  play: async ({ canvas }) => {
    await expect(
      await canvas.findByText('The counts could not be loaded. The rules still save as you wrote them.'),
    ).toBeVisible()
    await expect(canvas.getByRole('button', { name: 'Retry' })).toBeVisible()
  },
}

let countsAsked = 0

/** Retry stays where it is, busy, while the counts are asked again, so keyboard focus has somewhere to be. */
export const CountsRetryStaysPut: Story = {
  parameters: {
    msw: settingsMsw(
      http.post(api('/pageconversion/scope'), async () => {
        countsAsked += 1
        if (countsAsked === 1) return HttpResponse.json({ error: 'No' }, { status: 500 })
        await delay(60_000)
        return HttpResponse.json(pageConversionScope)
      }),
    ),
  },
  beforeEach: () => {
    countsAsked = 0
  },
  play: async ({ canvas, userEvent }) => {
    const retry = await canvas.findByRole('button', { name: 'Retry' })
    await userEvent.click(retry)
    await waitFor(() => expect(retry).toHaveAttribute('data-loading'))
    await expect(retry).toBeInTheDocument()
  },
}

let rulesAsked = 0

/** Retrying the rules keeps the plan on screen with the notice busy, rather than dropping to the skeleton. */
export const RulesRetryKeepsThePlan: Story = {
  parameters: {
    msw: settingsMsw(
      http.get(api('/pageconversion/rules'), async () => {
        rulesAsked += 1
        if (rulesAsked === 1) return HttpResponse.json({ error: 'No' }, { status: 500 })
        await delay(60_000)
        return HttpResponse.json({ rules: [] })
      }),
    ),
  },
  beforeEach: () => {
    rulesAsked = 0
  },
  play: async ({ canvas, userEvent }) => {
    const retry = await canvas.findByRole('button', { name: 'Retry' })
    await userEvent.click(retry)
    await waitFor(() => expect(retry).toHaveAttribute('data-loading'))
    await expect(retry).toBeInTheDocument()
    await expect(canvas.getByText('Every file')).toBeVisible()
  },
}

const pastTheClaimWindow = () => new Promise((resolve) => setTimeout(resolve, 600))
const toastsSaying = (text: string) =>
  [...document.querySelectorAll('.maki-toast')].filter((toast) => toast.textContent?.includes(text))

export const RulesFailToLoad: Story = {
  parameters: {
    msw: settingsMsw(
      http.get(api('/pageconversion/rules'), () => HttpResponse.json({ error: 'The rules table is locked' }, { status: 500 })),
    ),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Saved rules could not be loaded; saving will replace them.')).toBeVisible()
    await expect(canvas.getByRole('button', { name: 'Retry' })).toBeVisible()
    await expect(canvas.getByText('Every file')).toBeVisible()
    // Saving replaces the unknown rules, so there is something to save.
    await expect(canvas.getByRole('button', { name: 'Save only' })).toBeEnabled()
    // Said once, in the Callout.
    await pastTheClaimWindow()
    await expect(toastsSaying('The rules table is locked')).toHaveLength(0)
  },
}

let statusAsked = 0

/** The page's own status failing used to leave the skeleton up for good. Retry asks again and shows the plan. */
export const StatusFailsToLoad: Story = {
  parameters: {
    msw: settingsMsw(
      http.get(api('/pageconversion'), () => {
        statusAsked += 1
        return statusAsked === 1
          ? HttpResponse.json({ error: 'Page conversion is unavailable' }, { status: 500 })
          : HttpResponse.json(pageConversionIdle)
      }),
    ),
  },
  beforeEach: () => {
    statusAsked = 0
  },
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByText("Couldn't load page conversion")).toBeVisible()
    await pastTheClaimWindow()
    await expect(toastsSaying('Page conversion is unavailable')).toHaveLength(0)

    await userEvent.click(canvas.getByRole('button', { name: 'Retry' }))
    await expect(await canvas.findByRole('table', { name: 'Conversion plan' })).toBeVisible()
    expect(statusAsked).toBe(2)
  },
}

/** With the page still loading, nothing shows the rules error in place, so it toasts. */
export const RulesFailWhileThePageLoads: Story = {
  parameters: {
    msw: settingsMsw(
      http.get(api('/pageconversion/rules'), () => HttpResponse.json({ error: 'Rules unreadable' }, { status: 500 })),
      http.get(api('/pageconversion'), () => new Promise<never>(() => {})),
    ),
  },
  play: async () => {
    await waitFor(() => expect(toastsSaying('Rules unreadable')).toHaveLength(1))
  },
}

export const SlowCounts: Story = {
  parameters: {
    msw: settingsMsw(
      http.post(api('/pageconversion/scope'), async () => {
        await delay(60_000)
        return HttpResponse.json(pageConversionScope)
      }),
    ),
  },
  play: async ({ canvas }) => {
    await expect((await canvas.findAllByText('Counting files')).length).toBeGreaterThan(0)
  },
}

/** Targets set by hand match no place, so no card is picked and the line under the cards says so. */
export const CustomTargets: Story = {
  parameters: { msw: settingsMsw(settingsHandler(colourAvif)) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('The targets for files no rule covers match none of these places; picking one replaces them.')).toBeVisible()
    for (const name of [/^Only in Maki/, /^Also in apps like Mihon/, /^Also in KOReader/]) {
      await expect(canvas.getByRole('button', { name })).toHaveAttribute('aria-pressed', 'false')
    }
    await expect(canvas.queryByText('Sets the targets for files no rule covers.')).toBeNull()
  },
}

/** While the row's pages are found, the sheet holds the compare view's height so nothing jumps when they arrive. */
export const SheetHoldsTheCompareHeight: Story = {
  parameters: { msw: settingsMsw(http.post(api('/pageconversion/samples/row'), () => new Promise<never>(() => {}))) },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: chipName('Black-and-white pages, Everything else') }))
    const dialog = within(await body(canvasElement).findByRole('dialog'))
    const held = await dialog.findByLabelText('Loading the page')
    expect(held.getBoundingClientRect().height).toBeGreaterThanOrEqual(320)
  },
}

/** Picking a page before the row's pages arrive shows that page alone, not under a second placeholder. */
export const PickWhileRowPagesLoad: Story = {
  parameters: {
    msw: settingsMsw(
      http.post(api('/pageconversion/samples/row'), () => new Promise<never>(() => {})),
      http.get(api('/series'), () => HttpResponse.json([{ id: 1, title: 'Starlit Ferry', displayTitle: 'Starlit Ferry', sortTitle: 'Starlit Ferry' }])),
      http.get(api('/chapter'), () => HttpResponse.json(chaptersFor(1, { limit: 3, trailingMissing: 0 }))),
    ),
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: chipName('Black-and-white pages, Everything else') }))
    const sheet = within(await body(canvasElement).findByRole('dialog'))
    await sheet.findByLabelText('Loading the page')
    await userEvent.click(sheet.getByRole('button', { name: 'Pick another page' }))
    const picker = within(await body(canvasElement).findByRole('dialog', { name: 'Pick another page' }))
    await userEvent.click(await picker.findByRole('button', { name: 'Starlit Ferry' }))
    await userEvent.click(await picker.findByRole('button', { name: /Ch\. ?1\b/ }))
    await userEvent.click(picker.getByRole('button', { name: 'Compare this page' }))
    await waitFor(() => expect(body(canvasElement).queryByRole('dialog', { name: 'Pick another page' })).toBeNull())
    await waitFor(() => expect(canvasElement.ownerDocument.querySelector('.pc-compare-skeleton')).toBeNull())
  },
}

let rowSamplesAsked = 0

/** The row's pages fail to load: the sheet says so with Retry, not that the row has no pages. */
export const RowPagesFailToLoad: Story = {
  parameters: {
    msw: settingsMsw(
      http.post(api('/pageconversion/samples/row'), () => {
        rowSamplesAsked += 1
        return HttpResponse.json({ error: 'The sample index is busy' }, { status: 500 })
      }),
    ),
  },
  beforeEach: () => {
    rowSamplesAsked = 0
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: chipName('Black-and-white pages, Everything else') }))
    const sheet = within(await body(canvasElement).findByRole('dialog'))
    const title = await sheet.findByText("Couldn't load the pages for this row. Pick a page from your library instead.")
    const alert = title.closest('[role="alert"]') as HTMLElement
    await expect(sheet.queryByText(/^Maki found no /)).toBeNull()
    await userEvent.click(within(alert).getByRole('button', { name: 'Retry' }))
    await waitFor(() => expect(rowSamplesAsked).toBe(2))
  },
}
