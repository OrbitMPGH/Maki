import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse, type HttpHandler } from 'msw'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { api, delJson, getFail, getHang, getJson, postJson } from '../../../.storybook/mocks/api'
import * as d from '../../../.storybook/mocks/settings/data'
import {
  bodyOf, clickBtn, clickRole, dialogOf, isChecked, isDisabled, isEnabled, noRole, noText, openDialog, seeRole,
  seeRoles, seeText, textPlay, withMaxWidth, type ClickUser, type Scope, type TextMatch,
} from '../../../.storybook/storyHelpers'
import type { UpscalingState } from '../../api/upscaling'
import { UpscalingSection } from './UpscalingSection'
import { SETTINGS_TARGET_EVENT } from '../../components/settings/SettingsDrill'

const meta = {
  component: UpscalingSection,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: settingsMsw() },
  decorators: [withMaxWidth(860)],
} satisfies Meta<typeof UpscalingSection>

export default meta
type Story = StoryObj<typeof meta>
type PlayCtx = Parameters<NonNullable<Story['play']>>[0]

const openModels = (c: Scope, u: ClickUser) => openDialog(c, u, 'Manage models', 'Upscaling models')
const openAdvanced = (c: Scope, u: ClickUser) => openDialog(c, u, 'Advanced', 'Advanced')
const openPage = async (c: Scope, u: ClickUser, row: RegExp) => {
  await clickBtn(c, u, row)
  await c.findByRole('button', { name: /^Back/ })
}
const openWizard = async (c: Scope, u: ClickUser) => {
  await clickRole(c, u, 'switch', /Enable server upscaling/)
  return dialogOf('Set up server upscaling')
}
const next = async (w: Scope, u: ClickUser, steps = 1) => {
  for (let i = 0; i < steps; i++) {
    const b = await w.findByRole('button', { name: 'Next' })
    await waitFor(() => expect(b).toBeEnabled())
    await u.click(b)
  }
}

const hasVal = (s: Scope, role: string, name: TextMatch, v: string) => waitFor(() => expect(s.getByRole(role, { name })).toHaveValue(v))
const labelVal = (s: Scope, label: TextMatch, v: string) => waitFor(() => expect(s.getByLabelText(label)).toHaveValue(v))
const radioChecked = (s: Scope, name: TextMatch, checked = true) =>
  waitFor(() => expect(s.getByRole('radio', { name })).toHaveAttribute('aria-checked', String(checked)))
type Json = Parameters<typeof HttpResponse.json>[0]
const statusMsw = (state?: Json | null, ...extra: HttpHandler[]) =>
  state || extra.length ? { parameters: { msw: settingsMsw(...(state ? [getJson('/upscaling', state)] : []), ...extra) } } : {}

const story = (state: Json | null, fn: (ctx: PlayCtx) => Promise<unknown>, ...extra: HttpHandler[]): Story => ({
  ...statusMsw(state, ...extra),
  play: async (ctx) => { await fn(ctx) },
})
const adv = (state: Json | null, fn: (a: Scope, c: Scope, u: ClickUser) => Promise<unknown>): Story =>
  story(state, async ({ canvas, userEvent }) => fn(await openAdvanced(canvas, userEvent), canvas, userEvent))
const models = (state: Json | null, fn: (m: Scope, c: Scope, u: ClickUser) => Promise<unknown>, ...extra: HttpHandler[]): Story =>
  story(state, async ({ canvas, userEvent }) => fn(await openModels(canvas, userEvent), canvas, userEvent), ...extra)

const flipAdv = (
  before: Json, after: Json, method: 'post' | 'delete', path: string,
  fn: (a: Scope, c: Scope, u: ClickUser) => Promise<unknown>,
): Story => {
  let flipped = false
  return {
    beforeEach: () => { flipped = false },
    parameters: {
      msw: settingsMsw(
        getJson('/upscaling', () => (flipped ? after : before)),
        http[method](api(path), () => { flipped = true; return HttpResponse.json(after) }),
      ),
    },
    play: async ({ canvas, userEvent }) => { await fn(await openAdvanced(canvas, userEvent), canvas, userEvent) },
  }
}

const setupCalls: { starts: string[]; cancels: string[] } = { starts: [], cancels: [] }

const wizard = (state: UpscalingState, steps: number, fn: (w: Scope, c: Scope, u: ClickUser) => Promise<unknown>): Story => {
  let runId: string | null = null
  const answer = () => HttpResponse.json(
    state.setup?.measure && runId ? { ...state, setup: { ...state.setup, measure: { ...state.setup.measure, id: runId } } } : state,
  )
  return {
    parameters: {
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
    },
    beforeEach: () => { runId = null; setupCalls.starts = []; setupCalls.cancels = [] },
    play: async ({ canvas, userEvent }) => {
      const w = await openWizard(canvas, userEvent)
      await next(w, userEvent, steps)
      await fn(w, canvas, userEvent)
    },
  }
}

export const ReadyAndDownloading = story(null, async ({ canvas, userEvent }) => {
  await isChecked(canvas, 'switch', /Enable server upscaling/)
  await seeText(canvas, /^Maki 2x, SPAN-S,? and Real-ESRGAN$/, 'Runs on the CPU with OpenVINO')
  await seeRole(canvas, 'button', /^Page cache.*312 MB of 1,024 MB, 280 pages/)
  await noRole(canvas, 'button', /^Processing/)
  const m = await openModels(canvas, userEvent)
  for (const name of ['Maki 2x', 'SPAN-S', 'Real-ESRGAN']) await isChecked(m, 'checkbox', name)
  await seeText(m, 'Recommended', 'Downloading')
  await seeRole(m, 'img', 'Speed: Very fast')
  await waitFor(() => expect(m.getAllByRole('img', { name: 'Quality: Best' })).toHaveLength(1))
  await waitFor(() => expect(m.getAllByText('Ready')).toHaveLength(1))
  await waitFor(() => expect(m.getAllByText('Included')).toHaveLength(1))
  await expect(m.getAllByRole('button', { name: /^Delete / })).toHaveLength(1)
  await isEnabled(m, 'button', 'Delete SPAN-S')
  await isEnabled(m, 'button', 'Test speed of Maki 2x')
  await expect(m.getByRole('link', { name: 'Third-party notices' })).toHaveAttribute(
    'href', 'https://github.com/OrbitMPGH/Maki/blob/main/THIRD_PARTY_NOTICES.md',
  )
})
export const Loading = story(null, async ({ canvas }) => {
  await seeRole(canvas, 'heading', 'Server upscaling')
  await noRole(canvas, 'switch', /Enable server upscaling/)
}, getHang('/upscaling'))
export const LoadFailed = story(null, async ({ canvas }) => {
  await seeText(canvas, "Couldn't load the upscaling settings")
  await seeRole(canvas, 'button', 'Retry')
}, getFail('/upscaling'))

export const SummaryDoneOnCpu = story(null, async ({ canvas }) => {
  await seeText(canvas, 'Runs on the CPU with OpenVINO', 'OpenVINO measured 1.4 times as fast as ONNX Runtime on this server. About 1.2 s a page with Maki 2x.')
  await seeRole(canvas, 'button', 'Run setup again')
})
export const SummaryDoneOnGpu = story(d.upscalingSetupGpu, textPlay(
  'Runs on Intel Arc A310 LP', 'About 0.31 s a page with Maki 2x. The CPU takes over whenever the GPU cannot be used.',
))
export const SummarySetupNotRun = story(d.upscalingSetupNotRun, async ({ canvas }) => {
  await seeText(canvas, 'Runs on the CPU with ONNX Runtime', 'Setup not run', 'Not measured on this server yet. Setup checks whether another engine is faster here.')
  await seeRole(canvas, 'button', 'Run setup')
})

export const AdvancedModal = adv(null, async (a, _, u) => {
  await hasVal(a, 'textbox', 'Threads per page', '2')
  await labelVal(a, /^CPU engine/, 'Automatic')
  await isChecked(a, 'switch', /JPEG XL for colour pages/)
  await seeRole(a, 'button', 'Run setup again')
  await clickBtn(a, u, 'Done')
  await waitFor(() => expect(bodyOf().queryByRole('dialog', { name: 'Advanced' })).toBeNull())
})
export const AdvancedOnGpu = adv(d.upscalingSetupGpu, async (a) => {
  await labelVal(a, /^Runs on/, 'Intel Arc A310 LP')
  await seeText(a, 'Setup chooses these. A value set here stays until you change it or run setup again.')
})
export const DeepLinkOpensAdvanced = story(null, async ({ canvas, userEvent }) => {
  await openPage(canvas, userEvent, /^Page cache/)
  document.dispatchEvent(new CustomEvent(SETTINGS_TARGET_EVENT, { detail: 'upscaling-jpeg-xl' }))
  await seeRole(bodyOf(), 'dialog', 'Advanced')
  await waitFor(() => expect(canvas.queryByRole('button', { name: /^Back/ })).toBeNull())
})
export const PrepareAhead = story(d.upscalingPrepare, async ({ canvas, userEvent }) => {
  await seeRoles(canvas, 'button', /^Prepare ahead.*On, 9 chapters held/, /^Page cache.*312 MB of 1,024 MB, 912 pages/)
  await openPage(canvas, userEvent, /^Prepare ahead/)
  await isChecked(canvas, 'switch', /Prepare chapters ahead/)
  await seeText(canvas, /9 chapters held, 812 MB of 4,096 MB/, /38 pages still to make/)
  await hasVal(canvas, 'textbox', 'Series per reader', '8')
})
export const TierOff = story(d.upscalingOff, async ({ canvas }) => {
  await isChecked(canvas, 'switch', /Enable server upscaling/, false)
  await noRole(canvas, 'button', 'Manage models')
  await noRole(canvas, 'button', 'Advanced')
})
export const SwitchingOnAfterSetupMarksUnsaved = story({ ...d.upscalingOff, setup: d.setupDoneCpu }, async ({ canvas, userEvent }) => {
  await clickRole(canvas, userEvent, 'switch', /Enable server upscaling/)
  await seeText(canvas, 'Unsaved', 'None ticked')
  await isDisabled(canvas, 'button', 'Save')
  await noRole(bodyOf(), 'dialog', 'Set up server upscaling')
  const m = await openModels(canvas, userEvent)
  await isChecked(m, 'checkbox', 'SPAN-S', false)
  const unsized = (await m.findByRole('link', { name: 'xinntao (Real-ESRGAN)' })).closest('.meta-list')!
  await waitFor(() => {
    expect(unsized).toHaveTextContent('BSD-3-Clause')
    expect([...unsized.children].every((item) => item.textContent?.trim())).toBe(true)
  })
  await clickRole(m, userEvent, 'checkbox', 'SPAN-S')
  await clickBtn(m, userEvent, 'Done')
  await isEnabled(canvas, 'button', 'Save')
})

export const UntickingAModelMarksUnsaved = models(null, async (m, c, u) => {
  await isChecked(m, 'checkbox', 'SPAN-S')
  await clickRole(m, u, 'checkbox', 'SPAN-S')
  await seeText(m, 'Save the card to apply your picks.')
  await clickBtn(m, u, 'Done')
  await seeText(c, 'Unsaved', /^Maki 2x and Real-ESRGAN$/)
})
export const FailedDownload = models(d.upscalingFailed, async (m) => {
  await seeText(m, 'Failed', 'The download did not match its checksum and was removed.')
  await isEnabled(m, 'button', 'Try downloading Real-ESRGAN again')
})
export const TestSpeed = models(null, async (m, _, u) => {
  await isEnabled(m, 'button', 'Test speed of Maki 2x')
  await clickBtn(m, u, 'Test speed of Maki 2x')
  await seeRole(m, 'button', '5.5 s per sample page on the CPU. Test Maki 2x again')
})
export const JpegXlOffMarksUnsaved = adv(null, async (a, c, u) => {
  await isChecked(a, 'switch', /JPEG XL for colour pages/)
  await clickRole(a, u, 'switch', /JPEG XL for colour pages/)
  await seeText(a, 'Save the card to apply your changes.')
  await seeText(c, 'Unsaved')
  await isChecked(a, 'switch', /JPEG XL for colour pages/, false)
})
export const JpegXlUnavailable = adv(d.upscalingNoJpegXl, async (a) => {
  await isDisabled(a, 'switch', /JPEG XL for colour pages/)
  await isChecked(a, 'switch', /JPEG XL for colour pages/, false)
  await seeText(a, /this build of Maki has no JPEG XL library/)
})
export const CpuEngineMeasured = flipAdv(d.upscalingOn, d.upscalingCalibrating, 'post', '/upscaling/calibrate', async (a, _, u) => {
  await labelVal(a, /^CPU engine/, 'Automatic')
  await seeText(a, 'Using OpenVINO for Maki 2x.')
  await expect(a.queryByLabelText(/^Runs on/)).toBeNull()
  await clickBtn(a, u, 'Measure again')
  await seeText(a, 'Measuring which engine is faster on this server.')
})
export const CpuEngineChangeMarksUnsaved = adv(null, async (a, c, u) => {
  await u.click(await a.findByLabelText(/^CPU engine/))
  await clickRole(bodyOf(), u, 'option', 'ONNX Runtime')
  await seeText(c, 'Unsaved')
  await noRole(a, 'button', 'Measure again')
})
export const Calibrating = story(d.upscalingCalibrating, async ({ canvas, userEvent }) => {
  await seeText(canvas, 'Measuring pending')
  const a = await openAdvanced(canvas, userEvent)
  await seeText(a, 'Measuring which engine is faster on this server.')
  await isDisabled(a, 'button', 'Measure again')
})
export const ForcedByEnvironment = adv(d.upscalingForced, async (a) => {
  await seeText(a, 'Set by MAKI_UPSCALE_ENGINE.')
  await waitFor(() => {
    expect(a.getByLabelText(/^CPU engine/)).toBeDisabled()
    expect(a.getByLabelText(/^CPU engine/)).toHaveValue('OpenVINO')
  })
  await noRole(a, 'button', 'Measure again')
})
export const WithoutOpenVino = adv(d.upscalingNoOpenVino, async (a) => {
  await hasVal(a, 'textbox', 'Threads per page', '2')
  await expect(a.queryByLabelText(/^CPU engine/)).toBeNull()
  await expect(a.queryByLabelText(/^Runs on/)).toBeNull()
})
export const GpuInUse = story(d.upscalingGpu, async ({ canvas, userEvent }) => {
  await seeText(canvas, 'Runs on Intel Arc A310 LP', 'Setup not run')
  const a = await openAdvanced(canvas, userEvent)
  await labelVal(a, /^Runs on/, 'Automatic')
  await userEvent.click(a.getByLabelText(/^Runs on/))
  await seeRoles(bodyOf(), 'option', 'Intel Arc A310 LP', 'Intel UHD 770', 'CPU')
})
export const GpuRuntimeDownloading = adv(d.upscalingGpuInstalling, (a) =>
  seeText(a, "Downloading Intel's GPU runtime, 42%. Pages run on the CPU until it is ready."),
)
export const GpuRuntimeFailed = flipAdv(d.upscalingGpuRuntimeFailed, d.upscalingGpuInstalling, 'post', '/upscaling/gpu-runtime/install', async (a, _, u) => {
  await seeText(a, /^Intel's GPU runtime could not be downloaded\. Pages run on the CPU\./)
  await clickBtn(a, u, 'Try again')
  await seeText(a, /Downloading Intel's GPU runtime, 42%/)
})
export const GpuWithoutPermission = adv(d.upscalingGpuNoAccess, async (a, _, u) => {
  await seeText(a, "Intel graphics card can't be used: Maki has no permission to open /dev/dri.")
  await u.click(a.getByLabelText(/^Runs on/))
  await waitFor(() => expect(bodyOf().getByRole('option', { name: 'Intel graphics card' })).toHaveAttribute('data-combobox-disabled'))
})
export const RuntimeOnDiskOnCpu = flipAdv(d.upscalingGpuOnCpu, d.upscalingGpuRemoved, 'delete', '/upscaling/gpu-runtime', async (a, _, u) => {
  await labelVal(a, /^Runs on/, 'CPU')
  await seeText(a, /^Intel's GPU runtime is installed \(409 MB\)\./)
  await clickBtn(a, u, 'Remove')
  await waitFor(() => expect(a.queryByRole('button', { name: 'Remove' })).toBeNull())
})
export const PickingTheGpuNamesTheDownload = adv({
  ...d.upscalingGpuOnCpu,
  engine: {
    ...d.upscalingGpuOnCpu.engine,
    gpus: [{ kind: 'discrete', name: null, problem: null }],
    gpuRuntime: { state: 'notNeeded', percent: null, version: null, source: null, bytes: null, problem: null },
  },
}, async (a, c, u) => {
  await u.click(await a.findByLabelText(/^Runs on/))
  await clickRole(bodyOf(), u, 'option', 'Intel graphics card')
  await seeText(a, "The first use downloads Intel's GPU runtime, about 110 MB.")
  await seeText(c, 'Unsaved')
})
export const TestSpeedOnGpu = models(d.upscalingGpu, async (m, _, u) => {
  await isEnabled(m, 'button', 'Test speed of Maki 2x')
  await clickBtn(m, u, 'Test speed of Maki 2x')
  await seeRole(m, 'button', '0.8 s per sample page on Arc A310 LP. Test Maki 2x again')
}, postJson('/upscaling/benchmark', { seconds: 0.8, engine: 'openvino-gpu', device: 'Intel(R) Arc(TM) A310 LP Graphics (dGPU)' }))

export const SetupGpuAvailable = wizard(d.setupGpuAvailable, 0, async (w) => {
  await radioChecked(w, /Intel graphics card/, true)
  await radioChecked(w, /^CPU/, false)
  await seeText(w, 'Recommended', /Intel integrated graphics was also found/, 'Nothing changes until the last step.')
})
export const SetupIntegratedOnly = wizard(d.setupIntegratedOnly, 0, async (w, _, u) => {
  await radioChecked(w, /^CPU/, true)
  await noText(w, 'Recommended')
  await clickRole(w, u, 'radio', /Intel integrated graphics/)
  await radioChecked(w, /Intel integrated graphics/, true)
})
export const SetupGpuUnusable = wizard(d.setupGpuNoAccess, 0, async (w, _, u) => {
  await seeText(w, 'Not accessible', /Pass \/dev\/dri into the container\. On Unraid, install the Intel GPU TOP plugin first\./)
  await radioChecked(w, /^CPU/, true)
  await clickBtn(w, u, 'Check again')
  await seeText(w, 'Checked just now. Nothing changed.')
})
export const SetupNoGpu = wizard(d.setupNoGpu, 0, async (w) => {
  await seeText(w, 'Not found', /No Intel GPU was found/)
  await radioChecked(w, /^CPU/, true)
})
export const SetupArm = wizard(d.setupArm, 0, async (w) => {
  await seeText(w, 'GPU upscaling needs an Intel GPU in an x64 server. This server is Arm.', 'Nothing to download.')
  await noRole(w, 'button', 'Check again')
})
export const SetupClosedLeavesItOff = wizard(d.setupNoGpu, 0, async (w, c, u) => {
  await clickBtn(w, u, 'Cancel')
  await waitFor(() => expect(bodyOf().queryByRole('dialog', { name: 'Set up server upscaling' })).toBeNull())
  await isChecked(c, 'switch', /Enable server upscaling/, false)
  await noText(c, 'Unsaved')
})
export const SetupMeasuringCpu = wizard(d.setupCpuMeasuring, 1, async (w) => {
  await seeText(w, 'Measuring this server', '1.7 s a page', '46%', "A reader's page always goes first. Measuring pauses while someone reads.")
  await isDisabled(w, 'button', 'Next')
})
export const SetupPausedForAReader = wizard(d.setupCpuPaused, 1, async (w) => {
  await seeText(w, 'Paused while someone is reading')
  await seeRole(w, 'button', 'Continue with ONNX Runtime')
})
export const SetupMeasuringGpu = wizard(d.setupGpuMeasuring, 1, (w) =>
  seeText(w, 'Setting up Intel graphics card', "Download Intel's GPU runtime", '62%'),
)
export const SetupMeasureFailed = wizard(d.setupGpuFailed, 1, async (w) => {
  await seeText(w, "Intel graphics card can't be used: it crashed in a test run.", 'Installed, 409 MB')
  await seeRoles(w, 'button', 'Try again', 'Use the CPU instead')
})
export const SetupMeasureCouldNotStart = story(d.setupCpuMeasured, async ({ canvas, userEvent }) => {
  const w = await openWizard(canvas, userEvent)
  await next(w, userEvent)
  await seeText(w, 'Measuring could not start')
  await isEnabled(w, 'button', 'Try again')
  await clickBtn(w, userEvent, 'Back')
  await seeText(w, 'Where should pages be upscaled?')
}, postJson('/upscaling/setup/measure', { error: 'Something went wrong' }, 500), delJson('/upscaling/setup/measure', d.setupCpuMeasured))
export const SetupModelsOnCpu = wizard(d.setupCpuMeasured, 1, async (w, _, u) => {
  await seeText(w, 'Maki uses OpenVINO')
  await next(w, u)
  await seeText(w, 'Which models can readers pick?', '1.2 s a page')
  await isChecked(w, 'checkbox', /Maki 2x/)
  await isChecked(w, 'checkbox', /Real-ESRGAN/, false)
})
export const SetupModelsOnGpu = wizard(d.setupGpuMeasured, 1, async (w, _, u) => {
  await seeText(w, 'Intel Arc A310 LP is ready')
  await next(w, u)
  await isChecked(w, 'checkbox', /Real-ESRGAN/)
  await isChecked(w, 'checkbox', /Maki 2x/)
  await seeText(w, /fast enough for Real-ESRGAN/)
})
export const SetupFinish = wizard(d.setupCpuMeasured, 3, async (w) => {
  await seeText(w, 'Ready to turn on', '1.4 times as fast as ONNX Runtime on this server.')
  await isEnabled(w, 'button', 'Turn on upscaling')
})
export const SetupClosedWhileMeasuringThenReopened = wizard(d.setupCpuMeasured, 1, async (w, c, u) => {
  await seeText(w, 'Maki uses OpenVINO')
  const first = setupCalls.starts[0]
  await clickBtn(w, u, 'Close')
  await waitFor(() => expect(setupCalls.cancels).toContain(first))
  const w2 = await openWizard(c, u)
  await seeText(w2, 'Where should pages be upscaled?')
  await next(w2, u)
  await waitFor(() => expect(setupCalls.starts).toHaveLength(2))
  await expect(setupCalls.starts[1]).not.toBe(first)
})
export const SetupDeviceCardsAreARadioGroup = wizard(d.setupGpuNoAccess, 0, async (w) => {
  const group = await w.findByRole('radiogroup', { name: 'Where should pages be upscaled?' })
  await waitFor(() => expect(within(group).getAllByRole('radio')).toHaveLength(1))
  await seeRole(w, 'region', /Intel GPU/)
  const check = w.getByRole('button', { name: 'Check again' })
  await expect(check.closest('[role="radio"], [aria-disabled="true"]')).toBeNull()
  await expect(check).toBeEnabled()
})
