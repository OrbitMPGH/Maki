import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { api, failWith, neverResolve } from '../../../.storybook/mocks/api'
import {
  setupArm,
  setupCpuMeasured,
  setupCpuMeasuring,
  setupCpuPaused,
  setupGpuAvailable,
  setupGpuFailed,
  setupGpuMeasured,
  setupGpuMeasuring,
  setupGpuNoAccess,
  setupIntegratedOnly,
  setupNoGpu,
  upscalingCalibrating,
  upscalingFailed,
  upscalingForced,
  upscalingGpu,
  upscalingGpuInstalling,
  upscalingGpuNoAccess,
  upscalingGpuOnCpu,
  upscalingGpuRemoved,
  upscalingGpuRuntimeFailed,
  upscalingNoJpegXl,
  upscalingNoOpenVino,
  upscalingOff,
  upscalingOn,
  upscalingPrepare,
  upscalingSetupGpu,
  upscalingSetupNotRun,
} from '../../../.storybook/mocks/settings/data'
import { expectSaveAndUndo, storedRecord } from '../../../.storybook/mocks/settings/record'
import type { UpscalingSettings, UpscalingState } from '../../api/upscaling'
import { UpscalingSection } from './UpscalingSection'
import { SETTINGS_TARGET_EVENT } from '../../components/settings/SettingsDrill'

const meta = {
  component: UpscalingSection,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: settingsMsw() },
  decorators: [
    (Story) => (
      <div style={{ maxWidth: 860 }}>
        <Story />
      </div>
    ),
  ],
} satisfies Meta<typeof UpscalingSection>

export default meta
type Story = StoryObj<typeof meta>

// Every value differs from its default, so a field lost on the way shows in the request.
const stored = {
  enabled: true,
  models: ['span-s'],
  threads: 3,
  cacheMb: 2048,
  maxThreads: 8,
  jpegXl: false,
  jpegXlAvailable: true,
  prepare: { enabled: true, days: 30, series: 5, chapters: 2, mb: 2048 },
  device: 'cpu',
  cpuEngine: 'onnxruntime',
} satisfies UpscalingSettings
const recordOf = (seed: UpscalingSettings) =>
  storedRecord('/upscaling/settings', seed, {
    readPath: '/upscaling',
    answer: (settings) => ({ ...upscalingOn, settings }),
  })
const withRecord = (record: ReturnType<typeof recordOf>) => ({
  parameters: { msw: settingsMsw(...record.handlers) },
  beforeEach: record.reset,
})
const on = recordOf(stored)
const off = recordOf({ ...stored, enabled: false })

type Canvas = ReturnType<typeof within>
type User = { click: (element: Element) => Promise<void> }

const body = () => within(document.body)

// The model list opens in a modal from the card.
async function openModels(canvas: Canvas, userEvent: User) {
  await userEvent.click(await canvas.findByRole('button', { name: /^Models readers can pick/ }))
  return within(await body().findByRole('dialog', { name: 'Upscaling models' }))
}

// The page cache and prepare-ahead are drill rows that open a page in the card.
async function openPage(canvas: Canvas, userEvent: User, row: RegExp) {
  await userEvent.click(await canvas.findByRole('button', { name: row }))
  await canvas.findByRole('button', { name: /^Back/ })
}

// Runs on, the CPU engine, threads and JPEG XL are in the Advanced modal, opened from the setup summary.
async function openAdvanced(canvas: Canvas, userEvent: User) {
  await userEvent.click(await canvas.findByRole('button', { name: 'Advanced' }))
  return within(await body().findByRole('dialog', { name: 'Advanced' }))
}

// Turning the switch on before setup has run opens the wizard.
async function openWizard(canvas: Canvas, userEvent: User) {
  await userEvent.click(await canvas.findByRole('switch', { name: /Enable server upscaling/ }))
  return within(await body().findByRole('dialog', { name: 'Set up server upscaling' }))
}

async function next(wizard: Canvas, userEvent: User) {
  const button = await wizard.findByRole('button', { name: 'Next' })
  await waitFor(() => expect(button).toBeEnabled())
  await userEvent.click(button)
}

const withStatus = (state: object) => ({ msw: settingsMsw(http.get(api('/upscaling'), () => HttpResponse.json(state))) })

/** Every setup call answers with one state, so a story can stand on any step of the wizard. */
/** What the setup endpoints were asked, for stories that check starts and cancels. */
const setupCalls: { starts: string[]; cancels: string[] } = { starts: [], cancels: [] }

/**
 * Every setup call answers with one state, its measure under the id of the last run the wizard started, so a story can
 * stand on any step of the wizard. A cancelled run is gone.
 */
const wizardMsw = (state: UpscalingState) => {
  let runId: string | null = null
  const answer = () =>
    HttpResponse.json(
      state.setup?.measure && runId ? { ...state, setup: { ...state.setup, measure: { ...state.setup.measure, id: runId } } } : state,
    )
  return {
    msw: settingsMsw(
      http.get(api('/upscaling'), answer),
      http.post(api('/upscaling/setup/measure'), async ({ request }) => {
        runId = ((await request.json()) as { runId: string }).runId
        setupCalls.starts.push(runId)
        return answer()
      }),
      http.post(api('/upscaling/setup/measure/skip'), answer),
      http.delete(api('/upscaling/setup/measure'), ({ request }) => {
        const id = new URL(request.url).searchParams.get('runId')
        setupCalls.cancels.push(id ?? '')
        if (id === runId) runId = null
        return answer()
      }),
      http.post(api('/upscaling/setup/rescan'), answer),
    ),
    beforeEach: () => {
      runId = null
      setupCalls.starts = []
      setupCalls.cancels = []
    },
  }
}

const wizardStory = (state: UpscalingState) => {
  const { msw, beforeEach } = wizardMsw(state)
  return { parameters: { msw }, beforeEach }
}

export const ReadyAndDownloading: Story = {
  play: async ({ canvas, userEvent }) => {
    await waitFor(() => expect(canvas.getByRole('switch', { name: /Enable server upscaling/ })).toBeChecked())
    await expect(await canvas.findByText(/^Maki 2x, SPAN-S,? and Real-ESRGAN$/)).toBeVisible()
    await expect(await canvas.findByText('Runs on the CPU with OpenVINO')).toBeVisible()
    await waitFor(() => expect(canvas.getByRole('button', { name: /^Page cache.*312 MB of 1,024 MB, 280 pages/ })).toBeVisible())
    await expect(canvas.queryByRole('button', { name: /^Processing/ })).toBeNull()

    const models = await openModels(canvas, userEvent)
    await expect(await models.findByRole('checkbox', { name: 'Maki 2x' })).toBeChecked()
    await expect(models.getByRole('checkbox', { name: /^Maki 2x Pro/ })).not.toBeChecked()
    await expect(models.getByRole('checkbox', { name: 'SPAN-S' })).toBeChecked()
    await expect(models.getByRole('checkbox', { name: 'Real-ESRGAN' })).toBeChecked()
    await expect(models.getByText('Recommended')).toBeVisible()
    await expect(models.getByRole('img', { name: 'Speed: Very fast' })).toBeVisible()
    await waitFor(() => expect(models.getAllByRole('img', { name: 'Quality: Best' })).toHaveLength(1))
    await waitFor(() => expect(models.getAllByText('Ready')).toHaveLength(1))
    await waitFor(() => expect(models.getAllByText('Included')).toHaveLength(2))
    await expect(models.getAllByRole('button', { name: /^Delete / })).toHaveLength(1)
    await expect(models.getByText('Downloading')).toBeVisible()
    await waitFor(() => expect(models.getByRole('button', { name: 'Delete SPAN-S' })).toBeEnabled())
    await expect(models.getByRole('button', { name: 'Test speed of Maki 2x' })).toBeEnabled()
    await expect(models.getByRole('link', { name: 'Third-party notices' })).toHaveAttribute(
      'href',
      'https://github.com/OrbitMPGH/Maki/blob/main/THIRD_PARTY_NOTICES.md',
    )
  },
}

export const Loading: Story = {
  parameters: { msw: settingsMsw(http.get(api('/upscaling'), () => neverResolve())) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { name: 'Server upscaling' })).toBeVisible()
    await expect(canvas.queryByRole('switch', { name: /Enable server upscaling/ })).toBeNull()
  },
}

export const LoadFailed: Story = {
  parameters: { msw: settingsMsw(http.get(api('/upscaling'), () => failWith(500))) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText("Couldn't load the upscaling settings")).toBeVisible()
    await expect(canvas.getByRole('button', { name: 'Retry' })).toBeVisible()
  },
}

// ---- The setup summary on the card ----

/** Setup ran on the CPU and OpenVINO won. */
export const SummaryDoneOnCpu: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Runs on the CPU with OpenVINO')).toBeVisible()
    await expect(
      await canvas.findByText('OpenVINO measured 1.4 times as fast as ONNX Runtime on this server. About 1.2 s a page with Maki 2x.'),
    ).toBeVisible()
    await expect(canvas.getByRole('button', { name: 'Run setup again' })).toBeVisible()
  },
}

/** Setup ran on the Arc and every model runs there. */
export const SummaryDoneOnGpu: Story = {
  parameters: withStatus(upscalingSetupGpu),
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Runs on Intel Arc A310 LP')).toBeVisible()
    await expect(
      await canvas.findByText('About 0.31 s a page with Maki 2x. The CPU takes over whenever the GPU cannot be used.'),
    ).toBeVisible()
  },
}

/** On from before the wizard: settings kept, setup offered. */
export const SummarySetupNotRun: Story = {
  parameters: withStatus(upscalingSetupNotRun),
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Runs on the CPU with ONNX Runtime')).toBeVisible()
    await expect(canvas.getByText('Setup not run')).toBeVisible()
    await expect(canvas.getByText('Not measured on this server yet. Setup checks whether another engine is faster here.')).toBeVisible()
    await expect(canvas.getByRole('button', { name: 'Run setup' })).toBeVisible()
  },
}

export const AdvancedModal: Story = {
  play: async ({ canvas, userEvent }) => {
    const advanced = await openAdvanced(canvas, userEvent)
    await waitFor(() => expect(advanced.getByRole('textbox', { name: 'Threads per page' })).toHaveValue('2'))
    await waitFor(() => expect(advanced.getByLabelText(/^CPU engine/)).toHaveValue('Automatic'))
    await expect(advanced.getByRole('switch', { name: /JPEG XL for colour pages/ })).toBeChecked()
    await expect(advanced.getByRole('button', { name: 'Run setup again' })).toBeVisible()
    await userEvent.click(advanced.getByRole('button', { name: 'Done' }))
    await waitFor(() => expect(body().queryByRole('dialog', { name: 'Advanced' })).toBeNull())
  },
}

/** Advanced after setup ran on the Arc: Runs on names it, with the CPU engine, threads and JPEG XL. */
export const AdvancedOnGpu: Story = {
  parameters: withStatus(upscalingSetupGpu),
  play: async ({ canvas, userEvent }) => {
    const advanced = await openAdvanced(canvas, userEvent)
    await waitFor(() => expect(advanced.getByLabelText(/^Runs on/)).toHaveValue('Intel Arc A310 LP'))
    await expect(advanced.getByText('Setup chooses these. A value set here stays until you change it or run setup again.')).toBeVisible()
  },
}

/** A deep link to a control in the Advanced modal opens it, leaving a drill page first. */
export const DeepLinkOpensAdvanced: Story = {
  play: async ({ canvas, userEvent }) => {
    await openPage(canvas, userEvent, /^Page cache/)
    document.dispatchEvent(new CustomEvent(SETTINGS_TARGET_EVENT, { detail: 'upscaling-jpeg-xl' }))
    await expect(await body().findByRole('dialog', { name: 'Advanced' })).toBeVisible()
    await waitFor(() => expect(canvas.queryByRole('button', { name: /^Back/ })).toBeNull())
  },
}

export const PrepareAhead: Story = {
  parameters: withStatus(upscalingPrepare),
  play: async ({ canvas, userEvent }) => {
    await waitFor(() => expect(canvas.getByRole('button', { name: /^Prepare ahead.*On, 9 chapters held/ })).toBeVisible())
    await waitFor(() => expect(canvas.getByRole('button', { name: /^Page cache.*312 MB of 1,024 MB, 912 pages/ })).toBeVisible())
    await openPage(canvas, userEvent, /^Prepare ahead/)
    await waitFor(() => expect(canvas.getByRole('switch', { name: /Prepare chapters ahead/ })).toBeChecked())
    await expect(await canvas.findByText(/9 chapters held, 812 MB of 4,096 MB/)).toBeVisible()
    await expect(canvas.getByText(/38 pages still to make/)).toBeVisible()
    await waitFor(() => expect(canvas.getByRole('textbox', { name: 'Series per reader' })).toHaveValue('8'))
  },
}

export const TierOff: Story = {
  parameters: withStatus(upscalingOff),
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getByRole('switch', { name: /Enable server upscaling/ })).not.toBeChecked())
    await expect(canvas.queryByRole('button', { name: /^Models readers can pick/ })).toBeNull()
    await expect(canvas.queryByRole('button', { name: 'Advanced' })).toBeNull()
  },
}

/** Once setup has run, the switch is a plain setting again: it saves at once, with the rest as it was. */
export const SwitchingOnAfterSetup: Story = {
  ...withRecord(off),
  play: async ({ canvas, userEvent }) => {
    const toggle = await canvas.findByRole('switch', { name: 'Enable server upscaling' })
    await waitFor(() => expect(toggle).not.toBeChecked())
    await userEvent.click(toggle)
    await expect(await canvas.findByRole('button', { name: /^Models readers can pick SPAN-S/ })).toBeVisible()
    await expect(body().queryByRole('dialog', { name: 'Set up server upscaling' })).toBeNull()
    await expectSaveAndUndo(off, { enabled: true }, canvas, userEvent)
  },
}

/** Without a model the server would refuse the save, so Save waits for a tick. */
export const NoModelTicked: Story = {
  ...withRecord(on),
  play: async ({ canvas, userEvent }) => {
    const models = await openModels(canvas, userEvent)
    await userEvent.click(await models.findByRole('checkbox', { name: 'SPAN-S' }))
    await userEvent.click(models.getByRole('button', { name: 'Done' }))
    await expect(await canvas.findByRole('button', { name: 'Models readers can pick None ticked' })).toBeVisible()
    await expect(canvas.getByRole('button', { name: 'Save' })).toBeDisabled()
    await expect(on.sent).toHaveLength(0)
  },
}

/** Unticking a model in the modal is part of the card's draft: Save is on the card. */
export const UntickingAModelMarksUnsaved: Story = {
  play: async ({ canvas, userEvent }) => {
    const models = await openModels(canvas, userEvent)
    const span = await models.findByRole('checkbox', { name: 'SPAN-S' })
    await waitFor(() => expect(span).toBeChecked())
    await userEvent.click(span)
    await expect(await models.findByText('Save the card to apply your picks.')).toBeVisible()
    await userEvent.click(models.getByRole('button', { name: 'Done' }))
    await expect(await canvas.findByText('Models readers can pick is not saved')).toBeVisible()
    await expect(await canvas.findByText(/^Maki 2x and Real-ESRGAN$/)).toBeVisible()
  },
}

export const FailedDownload: Story = {
  parameters: withStatus(upscalingFailed),
  play: async ({ canvas, userEvent }) => {
    const models = await openModels(canvas, userEvent)
    await expect(await models.findByText('Failed')).toBeVisible()
    await expect(models.getByText('The download did not match its checksum and was removed.')).toBeVisible()
    await expect(models.getByRole('button', { name: 'Try downloading Real-ESRGAN again' })).toBeEnabled()
  },
}

export const TestSpeed: Story = {
  play: async ({ canvas, userEvent }) => {
    const models = await openModels(canvas, userEvent)
    const test = await models.findByRole('button', { name: 'Test speed of Maki 2x' })
    await waitFor(() => expect(test).toBeEnabled())
    await userEvent.click(test)
    await expect(await models.findByRole('button', { name: '5.5 s per sample page on the CPU. Test Maki 2x again' })).toBeVisible()
  },
}

/** The switch saves at once and leaves the typed number beside it, which waits for the card's Save. */
export const JpegXlSavesAtOnceThreadsWait: Story = {
  ...withRecord(on),
  play: async ({ canvas, userEvent }) => {
    const advanced = await openAdvanced(canvas, userEvent)
    const threads = await advanced.findByRole('textbox', { name: 'Threads per page' })
    await waitFor(() => expect(threads).toHaveValue('3'))
    await userEvent.clear(threads)
    await userEvent.type(threads, '6')
    await expect(await advanced.findByText('Save the card to apply your changes.')).toBeVisible()
    await userEvent.click(advanced.getByRole('switch', { name: 'JPEG XL for colour pages' }))
    await expectSaveAndUndo(on, { jpegXl: true }, advanced, userEvent)
    await expect(threads).toHaveValue('6')
    await userEvent.click(advanced.getByRole('button', { name: 'Done' }))
    await expect(await canvas.findByText('Threads per page is not saved')).toBeVisible()
    await userEvent.click(canvas.getByRole('button', { name: 'Save' }))
    await waitFor(() => expect(on.sent[2]).toEqual({ ...stored, threads: 6 }))
  },
}

/** The four limits stay as they are when the switch beside them saves. */
export const PrepareAheadSavesAtOnce: Story = {
  ...withRecord(on),
  play: async ({ canvas, userEvent }) => {
    await openPage(canvas, userEvent, /^Prepare ahead/)
    const days = await canvas.findByRole('textbox', { name: 'Read within (days)' })
    await userEvent.clear(days)
    await userEvent.type(days, '9')
    await userEvent.click(canvas.getByRole('switch', { name: /^Prepare chapters ahead/ }))
    await expectSaveAndUndo(on, { prepare: { ...stored.prepare, enabled: false } }, canvas, userEvent)
    await expect(await canvas.findByText('Read within (days) is not saved')).toBeVisible()
  },
}

export const JpegXlUnavailable: Story = {
  parameters: withStatus(upscalingNoJpegXl),
  play: async ({ canvas, userEvent }) => {
    const advanced = await openAdvanced(canvas, userEvent)
    const toggle = await advanced.findByRole('switch', { name: /JPEG XL for colour pages/ })
    await waitFor(() => {
      expect(toggle).toBeDisabled()
      expect(toggle).not.toBeChecked()
    })
    await waitFor(() => expect(advanced.getByText(/this build of Maki has no JPEG XL library/)).toBeVisible())
  },
}

/** A CPU-only server after calibration: no GPU, so only the CPU engine control, with what won. */
let recalibrated = false

export const CpuEngineMeasured: Story = {
  beforeEach: () => {
    recalibrated = false
  },
  parameters: {
    msw: settingsMsw(
      http.get(api('/upscaling'), () => HttpResponse.json(recalibrated ? upscalingCalibrating : upscalingOn)),
      http.post(api('/upscaling/calibrate'), () => {
        recalibrated = true
        return HttpResponse.json(upscalingCalibrating)
      }),
    ),
  },
  play: async ({ canvas, userEvent }) => {
    const advanced = await openAdvanced(canvas, userEvent)
    await waitFor(() => expect(advanced.getByLabelText(/^CPU engine/)).toHaveValue('Automatic'))
    await expect(await advanced.findByText('Using OpenVINO for Maki 2x.')).toBeVisible()
    await expect(advanced.queryByLabelText(/^Runs on/)).toBeNull()
    await userEvent.click(advanced.getByRole('button', { name: 'Measure again' }))
    await expect(await advanced.findByText('Measuring which engine is faster on this server.')).toBeVisible()
  },
}

/** Each change starts a measurement, so this one waits for Save. */
export const CpuEngineChangeMarksUnsaved: Story = {
  beforeEach: on.reset,
  parameters: { msw: settingsMsw(...on.handlers.slice(1)) },
  play: async ({ canvas, userEvent }) => {
    const advanced = await openAdvanced(canvas, userEvent)
    await userEvent.click(await advanced.findByLabelText(/^CPU engine/))
    await userEvent.click(await body().findByRole('option', { name: 'ONNX Runtime' }))
    await expect(await canvas.findByText('CPU engine is not saved')).toBeVisible()
    await expect(advanced.queryByRole('button', { name: 'Measure again' })).toBeNull()
    await expect(on.sent).toHaveLength(0)
  },
}

export const Calibrating: Story = {
  parameters: withStatus(upscalingCalibrating),
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByText('Measuring pending')).toBeVisible()
    const advanced = await openAdvanced(canvas, userEvent)
    await expect(await advanced.findByText('Measuring which engine is faster on this server.')).toBeVisible()
    await waitFor(() => expect(advanced.getByRole('button', { name: 'Measure again' })).toBeDisabled())
  },
}

export const ForcedByEnvironment: Story = {
  parameters: withStatus(upscalingForced),
  play: async ({ canvas, userEvent }) => {
    const advanced = await openAdvanced(canvas, userEvent)
    await expect(await advanced.findByText('Set by MAKI_UPSCALE_ENGINE.')).toBeVisible()
    await waitFor(() => {
      expect(advanced.getByLabelText(/^CPU engine/)).toBeDisabled()
      expect(advanced.getByLabelText(/^CPU engine/)).toHaveValue('OpenVINO')
    })
    await expect(advanced.queryByRole('button', { name: 'Measure again' })).toBeNull()
  },
}

/** An arm64 server: OpenVINO does not ship, so neither engine control is drawn. */
export const WithoutOpenVino: Story = {
  parameters: withStatus(upscalingNoOpenVino),
  play: async ({ canvas, userEvent }) => {
    const advanced = await openAdvanced(canvas, userEvent)
    await waitFor(() => expect(advanced.getByRole('textbox', { name: 'Threads per page' })).toHaveValue('2'))
    await expect(advanced.queryByLabelText(/^CPU engine/)).toBeNull()
    await expect(advanced.queryByLabelText(/^Runs on/)).toBeNull()
  },
}

/** An Arc A310 and integrated graphics on Automatic, from before setup: the summary leads with the card. */
export const GpuInUse: Story = {
  parameters: withStatus(upscalingGpu),
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByText('Runs on Intel Arc A310 LP')).toBeVisible()
    await expect(canvas.getByText('Setup not run')).toBeVisible()
    const advanced = await openAdvanced(canvas, userEvent)
    await waitFor(() => expect(advanced.getByLabelText(/^Runs on/)).toHaveValue('Automatic'))
    await userEvent.click(advanced.getByLabelText(/^Runs on/))
    await expect(await body().findByRole('option', { name: 'Intel Arc A310 LP' })).toBeVisible()
    await expect(body().getByRole('option', { name: 'Intel UHD 770' })).toBeVisible()
    await expect(body().getByRole('option', { name: 'CPU' })).toBeVisible()
  },
}

export const GpuRuntimeDownloading: Story = {
  parameters: withStatus(upscalingGpuInstalling),
  play: async ({ canvas, userEvent }) => {
    const advanced = await openAdvanced(canvas, userEvent)
    await expect(
      await advanced.findByText("Downloading Intel's GPU runtime, 42%. Pages run on the CPU until it is ready."),
    ).toBeVisible()
  },
}

let runtimeRetried = false

export const GpuRuntimeFailed: Story = {
  beforeEach: () => {
    runtimeRetried = false
  },
  parameters: {
    msw: settingsMsw(
      http.get(api('/upscaling'), () => HttpResponse.json(runtimeRetried ? upscalingGpuInstalling : upscalingGpuRuntimeFailed)),
      http.post(api('/upscaling/gpu-runtime/install'), () => {
        runtimeRetried = true
        return HttpResponse.json(upscalingGpuInstalling)
      }),
    ),
  },
  play: async ({ canvas, userEvent }) => {
    const advanced = await openAdvanced(canvas, userEvent)
    await expect(await advanced.findByText(/^Intel's GPU runtime could not be downloaded\. Pages run on the CPU\./)).toBeVisible()
    await userEvent.click(advanced.getByRole('button', { name: 'Try again' }))
    await expect(await advanced.findByText(/Downloading Intel's GPU runtime, 42%/)).toBeVisible()
  },
}

export const GpuWithoutPermission: Story = {
  parameters: withStatus(upscalingGpuNoAccess),
  play: async ({ canvas, userEvent }) => {
    const advanced = await openAdvanced(canvas, userEvent)
    await expect(
      await advanced.findByText("Intel graphics card can't be used: Maki has no permission to open /dev/dri."),
    ).toBeVisible()
    await userEvent.click(advanced.getByLabelText(/^Runs on/))
    await waitFor(() =>
      expect(body().getByRole('option', { name: 'Intel graphics card' })).toHaveAttribute('data-combobox-disabled'),
    )
  },
}

/** Runs on is CPU and the downloaded runtime is still on disk: it can be removed. */
let runtimeRemoved = false

export const RuntimeOnDiskOnCpu: Story = {
  beforeEach: () => {
    runtimeRemoved = false
  },
  parameters: {
    msw: settingsMsw(
      http.get(api('/upscaling'), () => HttpResponse.json(runtimeRemoved ? upscalingGpuRemoved : upscalingGpuOnCpu)),
      http.delete(api('/upscaling/gpu-runtime'), () => {
        runtimeRemoved = true
        return HttpResponse.json(upscalingGpuRemoved)
      }),
    ),
  },
  play: async ({ canvas, userEvent }) => {
    const advanced = await openAdvanced(canvas, userEvent)
    await waitFor(() => expect(advanced.getByLabelText(/^Runs on/)).toHaveValue('CPU'))
    await expect(await advanced.findByText(/^Intel's GPU runtime is installed \(409 MB\)\./)).toBeVisible()
    await userEvent.click(advanced.getByRole('button', { name: 'Remove' }))
    await waitFor(() => expect(advanced.queryByRole('button', { name: 'Remove' })).toBeNull())
  },
}

/** Picking the card when its runtime is not on disk yet says what the first use downloads. */
export const PickingTheGpuNamesTheDownload: Story = {
  parameters: withStatus({
    ...upscalingGpuOnCpu,
    engine: {
      ...upscalingGpuOnCpu.engine,
      gpus: [{ kind: 'discrete', name: null, problem: null }],
      gpuRuntime: { state: 'notNeeded', percent: null, version: null, source: null, bytes: null, problem: null },
    },
  }),
  play: async ({ canvas, userEvent }) => {
    const advanced = await openAdvanced(canvas, userEvent)
    await userEvent.click(await advanced.findByLabelText(/^Runs on/))
    await userEvent.click(await body().findByRole('option', { name: 'Intel graphics card' }))
    await expect(await advanced.findByText("The first use downloads Intel's GPU runtime, about 110 MB.")).toBeVisible()
    await expect(await canvas.findByText('Runs on is not saved')).toBeVisible()
  },
}

export const TestSpeedOnGpu: Story = {
  parameters: {
    msw: settingsMsw(
      http.get(api('/upscaling'), () => HttpResponse.json(upscalingGpu)),
      http.post(api('/upscaling/benchmark'), () =>
        HttpResponse.json({ seconds: 0.8, engine: 'openvino-gpu', device: 'Intel(R) Arc(TM) A310 LP Graphics (dGPU)' }),
      ),
    ),
  },
  play: async ({ canvas, userEvent }) => {
    const models = await openModels(canvas, userEvent)
    const test = await models.findByRole('button', { name: 'Test speed of Maki 2x' })
    await waitFor(() => expect(test).toBeEnabled())
    await userEvent.click(test)
    await expect(
      await models.findByRole('button', { name: '0.8 s per sample page on Arc A310 LP. Test Maki 2x again' }),
    ).toBeVisible()
  },
}

// ---- The setup wizard ----

/** A usable Arc is recommended and picked; the integrated graphics beside it is pointed at Advanced. */
export const SetupGpuAvailable: Story = {
  ...wizardStory(setupGpuAvailable),
  play: async ({ canvas, userEvent }) => {
    const wizard = await openWizard(canvas, userEvent)
    const gpu = await wizard.findByRole('radio', { name: /Intel graphics card/ })
    await waitFor(() => expect(gpu).toHaveAttribute('aria-checked', 'true'))
    await expect(wizard.getByText('Recommended')).toBeVisible()
    await expect(wizard.getByRole('radio', { name: /^CPU/ })).toHaveAttribute('aria-checked', 'false')
    await expect(wizard.getByText(/Intel integrated graphics was also found/)).toBeVisible()
    await expect(wizard.getByText('Nothing changes until the last step.')).toBeVisible()
  },
}

/** Integrated graphics alone can be picked but is never picked for you. */
export const SetupIntegratedOnly: Story = {
  ...wizardStory(setupIntegratedOnly),
  play: async ({ canvas, userEvent }) => {
    const wizard = await openWizard(canvas, userEvent)
    const gpu = await wizard.findByRole('radio', { name: /Intel integrated graphics/ })
    await waitFor(() => expect(wizard.getByRole('radio', { name: /^CPU/ })).toHaveAttribute('aria-checked', 'true'))
    await expect(wizard.queryByText('Recommended')).toBeNull()
    await userEvent.click(gpu)
    await waitFor(() => expect(gpu).toHaveAttribute('aria-checked', 'true'))
  },
}

/** A GPU the container cannot open: greyed, with the fix and Check again; the CPU is picked. */
export const SetupGpuUnusable: Story = {
  ...wizardStory(setupGpuNoAccess),
  play: async ({ canvas, userEvent }) => {
    const wizard = await openWizard(canvas, userEvent)
    await expect(await wizard.findByText('Not accessible')).toBeVisible()
    await expect(wizard.getByText(/Pass \/dev\/dri into the container\. On Unraid, install the Intel GPU TOP plugin first\./)).toBeVisible()
    await waitFor(() => expect(wizard.getByRole('radio', { name: /^CPU/ })).toHaveAttribute('aria-checked', 'true'))
    await userEvent.click(wizard.getByRole('button', { name: 'Check again' }))
    await expect(await wizard.findByText('Checked just now. Nothing changed.')).toBeVisible()
  },
}

export const SetupNoGpu: Story = {
  ...wizardStory(setupNoGpu),
  play: async ({ canvas, userEvent }) => {
    const wizard = await openWizard(canvas, userEvent)
    await expect(await wizard.findByText('Not found')).toBeVisible()
    await expect(wizard.getByText(/No Intel GPU was found/)).toBeVisible()
    await waitFor(() => expect(wizard.getByRole('radio', { name: /^CPU/ })).toHaveAttribute('aria-checked', 'true'))
  },
}

export const SetupArm: Story = {
  ...wizardStory(setupArm),
  play: async ({ canvas, userEvent }) => {
    const wizard = await openWizard(canvas, userEvent)
    await expect(await wizard.findByText('GPU upscaling needs an Intel GPU in an x64 server. This server is Arm.')).toBeVisible()
    await expect(wizard.queryByRole('button', { name: 'Check again' })).toBeNull()
    await expect(wizard.getByText('Nothing to download.')).toBeVisible()
  },
}

/** Closing setup before the last step leaves upscaling off. */
export const SetupClosedLeavesItOff: Story = {
  ...wizardStory(setupNoGpu),
  play: async ({ canvas, userEvent }) => {
    const wizard = await openWizard(canvas, userEvent)
    await userEvent.click(await wizard.findByRole('button', { name: 'Cancel' }))
    await waitFor(() => expect(body().queryByRole('dialog', { name: 'Set up server upscaling' })).toBeNull())
    await waitFor(() => expect(canvas.getByRole('switch', { name: /Enable server upscaling/ })).not.toBeChecked())
    await expect(canvas.queryByRole('button', { name: 'Save' })).toBeNull()
  },
}

export const SetupMeasuringCpu: Story = {
  ...wizardStory(setupCpuMeasuring),
  play: async ({ canvas, userEvent }) => {
    const wizard = await openWizard(canvas, userEvent)
    await next(wizard, userEvent)
    await expect(await wizard.findByText('Measuring this server')).toBeVisible()
    await expect(wizard.getByText('1.7 s a page')).toBeVisible()
    await expect(wizard.getByText('46%')).toBeVisible()
    await expect(wizard.getByText("A reader's page always goes first. Measuring pauses while someone reads.")).toBeVisible()
    await waitFor(() => expect(wizard.getByRole('button', { name: 'Next' })).toBeDisabled())
  },
}

export const SetupPausedForAReader: Story = {
  ...wizardStory(setupCpuPaused),
  play: async ({ canvas, userEvent }) => {
    const wizard = await openWizard(canvas, userEvent)
    await next(wizard, userEvent)
    await expect(await wizard.findByText('Paused while someone is reading')).toBeVisible()
    await expect(wizard.getByRole('button', { name: 'Continue with ONNX Runtime' })).toBeVisible()
  },
}

export const SetupMeasuringGpu: Story = {
  ...wizardStory(setupGpuMeasuring),
  play: async ({ canvas, userEvent }) => {
    const wizard = await openWizard(canvas, userEvent)
    await next(wizard, userEvent)
    await expect(await wizard.findByText('Setting up Intel graphics card')).toBeVisible()
    await expect(wizard.getByText("Download Intel's GPU runtime")).toBeVisible()
    await expect(wizard.getByText('62%')).toBeVisible()
  },
}

/** A GPU test that failed offers Try again or the CPU. */
export const SetupMeasureFailed: Story = {
  ...wizardStory(setupGpuFailed),
  play: async ({ canvas, userEvent }) => {
    const wizard = await openWizard(canvas, userEvent)
    await next(wizard, userEvent)
    await expect(await wizard.findByText("Intel graphics card can't be used: it crashed in a test run.")).toBeVisible()
    await expect(wizard.getByRole('button', { name: 'Try again' })).toBeVisible()
    await expect(wizard.getByRole('button', { name: 'Use the CPU instead' })).toBeVisible()
    await expect(wizard.getByText('Installed, 409 MB')).toBeVisible()
  },
}

/** A start the server refused leaves the step on Try again instead of Starting, and Back still leads out. */
export const SetupMeasureCouldNotStart: Story = {
  parameters: {
    msw: settingsMsw(
      http.get(api('/upscaling'), () => HttpResponse.json(setupCpuMeasured)),
      http.post(api('/upscaling/setup/measure'), () => HttpResponse.json({ error: 'Something went wrong' }, { status: 500 })),
      http.delete(api('/upscaling/setup/measure'), () => HttpResponse.json(setupCpuMeasured)),
    ),
  },
  play: async ({ canvas, userEvent }) => {
    const wizard = await openWizard(canvas, userEvent)
    await next(wizard, userEvent)
    await expect(await wizard.findByText('Measuring could not start')).toBeVisible()
    await expect(wizard.getByRole('button', { name: 'Try again' })).toBeEnabled()
    await userEvent.click(wizard.getByRole('button', { name: 'Back' }))
    await expect(await wizard.findByText('Where should pages be upscaled?')).toBeVisible()
  },
}

export const SetupModelsOnCpu: Story = {
  ...wizardStory(setupCpuMeasured),
  play: async ({ canvas, userEvent }) => {
    const wizard = await openWizard(canvas, userEvent)
    await next(wizard, userEvent)
    await expect(await wizard.findByText('Maki uses OpenVINO')).toBeVisible()
    await next(wizard, userEvent)
    await expect(await wizard.findByText('Which models can readers pick?')).toBeVisible()
    await waitFor(() => expect(wizard.getByRole('checkbox', { name: /^Maki 2x(?! Pro)/ })).toBeChecked())
    await expect(wizard.getByRole('checkbox', { name: /^Maki 2x Pro/ })).not.toBeChecked()
    await expect(wizard.getByText('1.2 s a page')).toBeVisible()
  },
}

export const SetupModelsOnGpu: Story = {
  ...wizardStory(setupGpuMeasured),
  play: async ({ canvas, userEvent }) => {
    const wizard = await openWizard(canvas, userEvent)
    await next(wizard, userEvent)
    await expect(await wizard.findByText('Intel Arc A310 LP is ready')).toBeVisible()
    await next(wizard, userEvent)
    await waitFor(() => expect(wizard.getByRole('checkbox', { name: /^Maki 2x Pro/ })).toBeChecked())
    await expect(wizard.getByRole('checkbox', { name: /^Maki 2x(?! Pro)/ })).toBeChecked()
    await expect(wizard.getByText(/fast enough for Maki 2x Pro/)).toBeVisible()
  },
}

export const SetupFinish: Story = {
  ...wizardStory(setupCpuMeasured),
  play: async ({ canvas, userEvent }) => {
    const wizard = await openWizard(canvas, userEvent)
    await next(wizard, userEvent)
    await next(wizard, userEvent)
    await next(wizard, userEvent)
    await expect(await wizard.findByText('Ready to turn on')).toBeVisible()
    await expect(wizard.getByText('1.4 times as fast as ONNX Runtime on this server.')).toBeVisible()
    await expect(wizard.getByRole('button', { name: 'Turn on upscaling' })).toBeEnabled()
  },
}

/** Closing during a measure stops that run by its id; reopening starts afresh instead of showing the old result. */
export const SetupClosedWhileMeasuringThenReopened: Story = {
  ...wizardStory(setupCpuMeasured),
  play: async ({ canvas, userEvent }) => {
    let wizard = await openWizard(canvas, userEvent)
    await next(wizard, userEvent)
    await expect(await wizard.findByText('Maki uses OpenVINO')).toBeVisible()
    const first = setupCalls.starts[0]
    await userEvent.click(wizard.getByRole('button', { name: 'Close' }))
    await waitFor(() => expect(setupCalls.cancels).toContain(first))

    wizard = await openWizard(canvas, userEvent)
    await expect(await wizard.findByText('Where should pages be upscaled?')).toBeVisible()
    await next(wizard, userEvent)
    await waitFor(() => expect(setupCalls.starts).toHaveLength(2))
    await expect(setupCalls.starts[1]).not.toBe(first)
  },
}

/** The device cards are one radio group; the unavailable GPU is not a radio, so its reason and Check again stay reachable. */
export const SetupDeviceCardsAreARadioGroup: Story = {
  ...wizardStory(setupGpuNoAccess),
  play: async ({ canvas, userEvent }) => {
    const wizard = await openWizard(canvas, userEvent)
    const group = await wizard.findByRole('radiogroup', { name: 'Where should pages be upscaled?' })
    await waitFor(() => expect(within(group).getAllByRole('radio')).toHaveLength(1))
    await expect(wizard.getByRole('region', { name: /Intel GPU/ })).toBeVisible()
    const check = wizard.getByRole('button', { name: 'Check again' })
    await expect(check.closest('[role="radio"], [aria-disabled="true"]')).toBeNull()
    await expect(check).toBeEnabled()
  },
}
