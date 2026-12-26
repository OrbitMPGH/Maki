import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse, type HttpHandler } from 'msw'
import { AfterSignIn } from '../../../../.storybook/AfterSignIn'
import { adminMe, api, failWith, neverResolve, readerMe, signedInAs } from '../../../../.storybook/mocks/api'
import { settingsMsw } from '../../../../.storybook/mocks/settings'
import {
  autoTagRules,
  dumpProgressDownloading,
  libraryDefaults,
  pageConversionOff,
  pageConversionRunning,
  recommendationIndex,
  rootFolderRules,
  rootFolders,
  upscalingGpu,
  upscalingOff,
} from '../../../../.storybook/mocks/settings/data'
import { onPhone } from '../../../../.storybook/phone'
import { announceSettingsTarget } from '../../../components/settings/settingsTarget'
import SettingsPage from '../../SettingsPage'

/** Rules as lists rather than the empty answers of the shared mocks. */
const withRules = [
  http.get(api('/rootfolder/rules'), () => HttpResponse.json(rootFolderRules)),
  http.get(api('/tags/rules'), () => HttpResponse.json(autoTagRules)),
]
const at = (search: string, ...handlers: HttpHandler[]) => ({
  router: { path: '/settings', initialEntries: [`/settings?${search}`] },
  msw: settingsMsw(...handlers, ...withRules),
})

const meta = {
  title: 'Pages/Settings/Library tab',
  component: SettingsPage,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen', ...at('tab=library') },
  render: () => (
    <AfterSignIn>
      <SettingsPage />
    </AfterSignIn>
  ),
} satisfies Meta<typeof SettingsPage>

export default meta
type Story = StoryObj<typeof meta>

type Canvas = ReturnType<typeof within>
/** A row of the tab. The list of settings beside it has buttons with the same names. */
async function rowOf(canvas: Canvas, name: RegExp | string) {
  await canvas.findAllByRole('heading', { level: 2 })
  return within(document.querySelector<HTMLElement>('.settings-content')!).findByRole('button', { name }, { timeout: 5000 })
}
const body = () => within(document.body)
const inSight = (el: Element) => el.closest('[hidden], [inert]') === null && el.getClientRects().length > 0

const SECTIONS = ['Folders', 'Names and files', 'Pages in the reader', 'New series', 'Catalogue data', 'Deleted and replaced files']

export const Default: Story = {
  play: async ({ canvas }) => {
    for (const name of SECTIONS) await expect(await canvas.findByRole('heading', { name })).toBeVisible()
    await expect(await rowOf(canvas, /^\/library\/manga.*842 GB free, 5 GB kept free/)).toBeVisible()
    await expect(await rowOf(canvas, /^Z:\\old-archive.*Can't be reached/)).toBeVisible()
    await expect(await rowOf(canvas, /^Where new series go/)).toBeVisible()
    await expect(await rowOf(canvas, /^Drop folder Off/)).toBeVisible()
    await expect(await rowOf(canvas, /^Naming Lanterns Over Kasumi - c012/)).toBeVisible()
    await expect(await rowOf(canvas, /^Server upscaling Maki 2x and 2 more on CPU/)).toBeVisible()
    await expect(await rowOf(canvas, /^Watermarks Off/)).toBeVisible()
    await expect(await rowOf(canvas, /^Monitoring Smart/)).toBeVisible()
    await expect(await rowOf(canvas, /^Incognito Full for Pornographic, no scrobble for Erotica, off for the rest/)).toBeVisible()
    await expect(await rowOf(canvas, /^Recycle bin/)).toBeVisible()
  },
}

/** Nothing set up yet: the way to add a folder stands in the section itself. */
export const Fresh: Story = {
  parameters: at(
    'tab=library',
    http.get(api('/rootfolder'), () => HttpResponse.json([])),
    http.get(api('/rootfolder/rules'), () => HttpResponse.json([])),
    http.get(api('/tags/rules'), () => HttpResponse.json([])),
    http.get(api('/pageconversion'), () => HttpResponse.json(pageConversionOff)),
    http.get(api('/upscaling'), () => HttpResponse.json(upscalingOff)),
    http.get(api('/recyclebin'), () => HttpResponse.json({ retentionDays: 14, totalBytes: 0, entries: [] })),
    http.get(api('/settings/library'), () => HttpResponse.json({ ...libraryDefaults, incognitoByRating: {} })),
    http.get(api('/settings/metadata'), () => HttpResponse.json({ dumpPresent: false, dumpSizeBytes: null, dumpRefreshedAt: null, dumpDownloadFailed: false })),
  ),
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('New series need a root folder to go in.')).toBeVisible()
    await expect(await canvas.findByRole('textbox', { name: 'Path' })).toBeVisible()
    await expect(await rowOf(canvas, 'Where new series go The first folder')).toBeVisible()
    await expect(await rowOf(canvas, 'Auto-tag rules None')).toBeVisible()
    await expect(await rowOf(canvas, 'Page conversion Off')).toBeVisible()
    await expect(await rowOf(canvas, 'Server upscaling Off')).toBeVisible()
    await expect(await rowOf(canvas, 'Incognito Off')).toBeVisible()
    await expect(await rowOf(canvas, 'Recycle bin Empty')).toBeVisible()
  },
}

/** A pass over the library, a download of the catalogue and an index, all at once. */
export const Busy: Story = {
  parameters: at(
    'tab=library',
    http.get(api('/pageconversion'), () => HttpResponse.json(pageConversionRunning)),
    http.get(api('/upscaling'), () => HttpResponse.json(upscalingGpu)),
    http.get(api('/settings/metadata/dump-progress'), () => HttpResponse.json(dumpProgressDownloading)),
    http.get(api('/settings/recommendations'), () =>
      HttpResponse.json({ ...recommendationIndex, running: true, phase: 'embedding', scanned: 41_200 }),
    ),
    http.get(api('/settings/watermarks'), () =>
      HttpResponse.json({ enabled: true, files: 12, series: 2, searched: 402, total: 1739, working: null, idle: false }),
    ),
  ),
  play: async ({ canvas }) => {
    await expect(await rowOf(canvas, /^Page conversion.*1,530 files to go/)).toBeVisible()
    await expect(await rowOf(canvas, /^Server upscaling.*Arc A310/)).toBeVisible()
    await expect(await rowOf(canvas, /^Metadata database Refreshing, \d+%/)).toBeVisible()
    await expect(await rowOf(canvas, /^Semantic search & recommendations Indexing, 41,200 of/)).toBeVisible()
    await expect(await rowOf(canvas, /^Watermarks On, 402 of 1,739 files searched/)).toBeVisible()
  },
}

/** One disk is gone, one is nearly full. */
export const FolderUnreachable: Story = {
  parameters: at(
    'tab=library',
    http.get(api('/rootfolder'), () =>
      HttpResponse.json([{ ...rootFolders[0], accessible: false, freeSpace: null, totalSpace: null }, { ...rootFolders[1], freeSpace: 3 * 1024 ** 3 }]),
    ),
  ),
  play: async ({ canvas }) => {
    await expect(await rowOf(canvas, /^\/library\/manga.*Can't be reached/)).toBeVisible()
    await expect(await rowOf(canvas, /^\/library\/webtoons.*3 GB free, 5 GB kept free/)).toBeVisible()
  },
}

export const Loading: Story = {
  parameters: at(
    'tab=library',
    ...['/settings/library', '/settings/watermarks', '/upscaling', '/recyclebin'].map((path) => http.get(api(path), neverResolve)),
  ),
  play: async ({ canvas, canvasElement }) => {
    await expect(await rowOf(canvas, 'Recycle bin')).toBeVisible()
    await expect(canvasElement.querySelector('.settings-summary-wait')).toBeVisible()
  },
}

export const FailedToLoad: Story = {
  parameters: at(
    'tab=library',
    ...['/settings/library', '/settings/watermarks', '/upscaling', '/recyclebin', '/rootfolder'].map((path) =>
      http.get(api(path), () => failWith(500)),
    ),
  ),
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByText("Couldn't load the root folders")).toBeVisible()
    await userEvent.click(await rowOf(canvas, "Watermarks Couldn't load"))
    await waitFor(() => expect(canvas.getAllByText("Couldn't load this section").filter(inSight)).toHaveLength(2))
  },
}

/** What a folder's page holds, and the question before it goes. */
export const RemoveFolderAsks: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await rowOf(canvas, /^\/library\/webtoons/))
    await expect(await canvas.findByRole('textbox', { name: 'Free space to keep' })).toBeVisible()
    await expect(await canvas.findByRole('button', { name: 'Edit root folder' })).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: 'Remove folder' }))
    const dialog = within(await body().findByRole('dialog', { name: /^Remove this root folder/ }))
    await expect(await dialog.findByRole('button', { name: 'Remove folder' })).toBeVisible()
  },
}

export const RenameAsks: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await rowOf(canvas, /^Naming/))
    const rename = await canvas.findByRole('button', { name: 'Rename every series to current format' })
    await waitFor(() => expect(rename).toBeEnabled())
    await userEvent.click(rename)
    const dialog = within(await body().findByRole('dialog', { name: /^Rename every series/ }))
    await expect(await dialog.findByRole('button', { name: 'Rename all' })).toBeVisible()
  },
}

/** Typed on a page that is closed again: the row says so, and leaving the tab asks. */
export const UnsavedFormat: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await rowOf(canvas, /^Naming/))
    const field = await canvas.findByRole('textbox', { name: 'Chapter file format' })
    await waitFor(() => expect(field).toHaveValue(libraryDefaults.chapterFormat))
    await userEvent.type(field, ' extra')
    await expect(await canvas.findByRole('button', { name: 'Save' })).toBeVisible()
    await userEvent.click(canvas.getByRole('button', { name: 'Back Naming' }))
    await expect(await rowOf(canvas, /^Naming.*Not saved/)).toHaveFocus()
    await userEvent.click(canvas.getByRole('tab', { name: 'Account' }))
    await expect(await body().findByText('Discard unsaved changes?')).toBeVisible()
    await userEvent.click(await body().findByRole('button', { name: 'Keep editing' }))
    await expect(await canvas.findByRole('tab', { name: 'Library', selected: true })).toBeVisible()
  },
}

/** Every id a link can name inside Server upscaling opens what holds it. */
export const UpscalingLinks: Story = {
  parameters: at(
    'tab=library',
    http.get(api('/upscaling'), () =>
      HttpResponse.json({ ...upscalingGpu, settings: { ...upscalingGpu.settings, prepare: { enabled: true, days: 14, series: 8, chapters: 1, mb: 4096 } } }),
    ),
  ),
  play: async ({ canvas, userEvent }) => {
    const shown = (id: string) => [...document.querySelectorAll(`[id="setting-${id}"]`)].some(inSight)
    for (const id of ['upscaling-setup', 'prepare-ahead', 'upscaling-maki-2x-pro', 'upscaling-jpeg-xl', 'upscaling-device', 'upscaling-cpu-engine']) {
      await rowOf(canvas, /^Server upscaling/)
      announceSettingsTarget(id)
      await expect(await canvas.findByRole('button', { name: 'Back Server upscaling' })).toBeVisible()
      // The new model has no control of its own on the page: it is a line in the list of models.
      if (id !== 'upscaling-maki-2x-pro') await waitFor(() => expect(shown(id), id).toBe(true))
      const dialog = body().queryByRole('dialog', { name: /^Advanced/ })
      if (dialog) await userEvent.click(within(dialog).getByRole('button', { name: 'Close' }))
      await waitFor(() => expect(body().queryByRole('dialog', { name: /^Advanced/ })).toBeNull())
      await userEvent.click(canvas.getByRole('button', { name: 'Back Server upscaling' }))
    }
  },
}

/** After an upgrade, with a setting that is new on a page of almost every section. */
export const NewMarks: Story = {
  parameters: at(
    'tab=library',
    http.get(api('/system/status'), () => HttpResponse.json({ version: '0.43.0', upgradedFrom: '0.36.0' })),
  ),
  play: async ({ canvas }) => {
    for (const name of [/^\/library\/manga New/, /^Where new series go New/, /^Naming New/, /^Server upscaling New/, /^Monitoring New/]) {
      await expect(await rowOf(canvas, name)).toBeVisible()
    }
  },
}

/** May tag series and empty the bin, and nothing else here. */
export const Member: Story = {
  parameters: at(
    'tab=library',
    signedInAs({
      ...readerMe,
      permissions: 'ManageTags, DeleteSeries',
      permissionNames: adminMe.permissionNames.filter((p) => p === 'ManageTags' || p === 'DeleteSeries'),
    }),
  ),
  play: async ({ canvas }) => {
    await expect(await rowOf(canvas, /^Auto-tag rules 2 rules, 1 on/)).toBeVisible()
    await expect(await rowOf(canvas, /^Recycle bin/)).toBeVisible()
    await expect(canvas.queryByRole('heading', { name: 'Folders' })).toBeNull()
    await expect(canvas.queryByRole('button', { name: /^Monitoring/ })).toBeNull()
  },
}

export const Phone: Story = { ...onPhone(), parameters: { ...meta.parameters, ...onPhone().parameters }, play: Default.play }
