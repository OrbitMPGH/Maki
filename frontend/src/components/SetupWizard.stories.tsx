import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { layerHandlers } from '../../.storybook/mocks/shell/use'
import { downloadingDump, rootFolderFixtures, wizardHandlers, type WizardOptions } from '../../.storybook/mocks/shell/wizard'
import { bodyOf, clickBtn, clickRole, dialogOf, isChecked, isDisabled, noRole, noText, phoneViewport, route, seeRole, seeText, type ClickUser, type Scope } from '../../.storybook/storyHelpers'
import SetupWizard from './SetupWizard'

const wizard = (options: WizardOptions = {}) => layerHandlers(() => wizardHandlers(options))
const [f0] = rootFolderFixtures
const TITLES = ['Welcome to Maki', 'Library', 'Metadata and Discover', 'What to download', 'Connections', "You're set"]
const meta = { component: SetupWizard, tags: ['ai-generated'], parameters: { layout: 'fullscreen', ...route('/') }, beforeEach: wizard() } satisfies Meta<typeof SetupWizard>
export default meta
type Story = StoryObj<typeof meta>
type PlayCtx = Parameters<NonNullable<Story['play']>>[0]

async function openStep(b: Scope, u: ClickUser, step: number) {
  await b.findByRole('heading', { name: TITLES[0] })
  for (let i = 1; i <= step; i++) {
    await clickBtn(b, u, 'Continue')
    await b.findByRole('heading', { name: TITLES[i] })
  }
}

const step = (n: number, run: (b: Scope, u: PlayCtx['userEvent'], el: HTMLElement) => Promise<void>, opts?: WizardOptions): Story => ({
  ...(opts ? { beforeEach: wizard(opts) } : {}),
  play: async ({ canvasElement, userEvent }) => {
    const b = bodyOf(canvasElement)
    await openStep(b, userEvent, n)
    await run(b, userEvent, canvasElement)
  },
})

export const Welcome: Story = {
  play: async ({ canvasElement }) => {
    const b = bodyOf(canvasElement)
    await seeRole(b, 'dialog')
    await seeRole(b, 'heading', 'Welcome to Maki')
    await waitFor(() => expect(b.getAllByText('Step 1 of 6').length).toBeGreaterThan(0))
    await seeRole(b, 'button', 'Continue')
    await expect(await b.findByRole('radiogroup', { name: 'Background' })).toBeInTheDocument()
  },
}
export const WelcomeOnPhone: Story = { ...phoneViewport, play: async ({ canvasElement }) => { await seeRole(bodyOf(canvasElement), 'heading', 'Welcome to Maki') } }
export const LibraryWithoutFolders = step(1, async (b) => {
  await seeRole(b, 'textbox', 'Folder path')
  await isDisabled(b, 'button', 'Add folder')
  await seeText(b, 'No folder yet', 'Series need a library folder to download into.')
})
export const LibraryAddFolder = step(1, async (b, u) => {
  await seeText(b, '/library/manga')
  await u.type(await b.findByRole('textbox', { name: 'Folder path' }), '/mnt/new-shelf')
  const add = await b.findByRole('button', { name: 'Add folder' })
  await waitFor(() => expect(add).toBeEnabled())
  await u.click(add)
  await seeText(b, '/mnt/new-shelf')
  await waitFor(() => expect(b.getByRole('textbox', { name: 'Folder path' })).toHaveValue(''))
}, { folders: [f0] })
export const LibraryWithFolderHasNoNote = step(1, async (b) => {
  await seeText(b, '/library/manga')
  await noText(b, 'Series need a library folder to download into.')
}, { folders: [f0] })
export const LibraryRemoveFolder = step(1, async (b, u, el) => {
  await b.findByText('/mnt/archive/manhwa')
  await u.click((await b.findAllByRole('button', { name: 'Remove root folder' }))[1])
  await clickBtn(await dialogOf('Remove this root folder?', el), u, 'Remove folder')
  await waitFor(() => expect(b.queryByText('/mnt/archive/manhwa')).toBeNull())
  await seeText(b, '/library/manga')
}, { folders: rootFolderFixtures })
export const LibraryUnreachableFolder = step(1, async (b) => { await seeText(b, "Maki can't reach this folder") }, {
  folders: [f0, { id: 3, path: '/mnt/offline-nas/manga', freeSpace: null, accessible: false }],
})
export const DiscoveryStep = step(2, async (b) => {
  await seeText(b, 'Metadata database ready', 'Database ready')
  await noRole(b, 'switch', /local copy/i)
}, { metadata: { dumpPresent: true } })
export const DiscoveryWhileDownloading = step(2, async (b) => { await seeRole(b, 'progressbar', 'Downloading metadata database') }, { dump: downloadingDump })
export const DiscoveryRecommendationsOff = step(2, async (b, u) => {
  const name = /Semantic search and recommendations/
  const toggle = await b.findByRole('switch', { name })
  await waitFor(() => expect(toggle).not.toBeChecked())
  await u.click(toggle)
  await isChecked(b, 'switch', name)
}, { recommendations: { embeddingModel: 'off', vectorCount: 0 } })
export const DownloadsStep = step(3, async (b, u) => {
  await seeText(b, 'Languages to download')
  await clickRole(b, u, 'switch', 'Skip specials on new series')
  await isChecked(b, 'switch', 'Skip specials on new series')
})
export const DownloadsKeepsOneLanguage = step(3, async (b, u) => {
  await clickRole(b, u, 'switch', 'Enable English')
  const alert = await b.findByRole('alert')
  await expect(alert).toHaveTextContent('At least one language must stay enabled.')
  await expect(alert).toHaveClass('note')
  await isChecked(b, 'switch', 'Enable English')
}, { languages: { order: ['en'], disabled: [], available: ['en', 'ja'] } })
export const ConnectionsStep = step(4, async (b, u) => {
  const flare = await b.findByRole('button', { name: /FlareSolverr/ })
  await waitFor(() => expect(flare).toHaveAttribute('aria-expanded', 'false'))
  await u.click(flare)
  await waitFor(() => expect(flare).toHaveAttribute('aria-expanded', 'true'))
  await waitFor(() => expect(b.getAllByText('Not set')).toHaveLength(4))
})
export const ConnectionsSaved = step(4, async (b) => {
  await waitFor(() => expect(b.getAllByText('Saved')).toHaveLength(2))
  await seeText(b, '2 connected')
}, { connections: { flaresolverr: { url: 'http://192.168.1.10:8191' }, kavita: { url: 'http://192.168.1.10:5000', apiKey: 'test-key', pathMapFrom: null, pathMapTo: null } } })
export const UnsavedConnectionWarning = step(4, async (b, u) => {
  const flare = await clickBtn(b, u, /FlareSolverr/)
  const panel = document.getElementById(flare.getAttribute('aria-controls') ?? '')
  if (!panel) throw new Error('FlareSolverr panel not found')
  await u.type(await within(panel).findByLabelText('URL'), 'http://localhost:8191')
  await clickBtn(b, u, 'Continue')
  await waitFor(() => expect(b.getByRole('status')).toHaveTextContent('A connection has unsaved changes.'))
  await clickBtn(b, u, 'Continue without saving')
  await seeRole(b, 'heading', "You're set")
})
export const FinishWithoutFolders = step(5, async (b, u) => {
  await seeText(b, 'No library folder yet. Series need one to download into.')
  await clickBtn(b, u, 'Add one')
  await seeRole(b, 'heading', 'Library')
})
export const FinishAllSet = step(5, async (b) => {
  await seeText(b, '2 library folders', 'Local MangaBaka database ready', 'Connected: FlareSolverr', 'Where to go next')
}, { folders: rootFolderFixtures, metadata: { dumpPresent: true }, connections: { flaresolverr: { url: 'http://192.168.1.10:8191' } } })
export const FinishWaitsForDatabase = step(5, async (b, u) => {
  await isDisabled(b, 'button', 'Finish setup')
  await seeText(b, 'Waiting for the metadata database.')
  await isDisabled(b, 'button', /Add a series/)
  await clickBtn(b, u, 'See progress')
  await seeRole(b, 'progressbar', 'Downloading metadata database')
}, { folders: [f0], dump: downloadingDump })
export const FinishSetup = step(5, async (b, u) => {
  await clickBtn(b, u, 'Finish setup')
  await waitFor(() => expect(b.queryByRole('dialog')).toBeNull())
}, { folders: [f0], metadata: { dumpPresent: true } })
export const SkipSetup: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const b = bodyOf(canvasElement)
    await b.findByRole('heading', { name: 'Welcome to Maki' })
    await userEvent.click((await b.findAllByRole('button', { name: 'Skip setup' }))[0])
    await waitFor(() => expect(b.queryByRole('dialog')).toBeNull())
  },
}
export const JumpFromTheRail: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const b = bodyOf(canvasElement)
    await b.findByRole('heading', { name: 'Welcome to Maki' })
    const rail = within(await b.findByRole('navigation', { name: 'Setup steps' }))
    await clickBtn(rail, userEvent, /Downloads/)
    await seeRole(b, 'heading', 'What to download')
    await waitFor(() => expect(rail.getByRole('button', { name: /Downloads/ })).toHaveAttribute('aria-current', 'step'))
  },
}
export const AlreadyCompleted: Story = {
  beforeEach: wizard({ completed: true }),
  play: async ({ canvasElement }) => {
    await new Promise((r) => setTimeout(r, 150))
    await noRole(bodyOf(canvasElement), 'dialog')
  },
}
