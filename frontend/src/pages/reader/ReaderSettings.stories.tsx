import { useState, type ComponentProps } from 'react'
import { Group } from '@mantine/core'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { pageImage } from '../../../.storybook/mocks/api'
import { chapters, makeManifest, mangaPrefs, readingProfiles, webtoonPrefs } from '../../../.storybook/mocks/entry/fixtures'
import {
  bodyOf, calledWith, clickBtn, clickRole, clickText, isChecked, isDisabled, isEnabled,
  noRole, noText, phoneViewport, seeRole, seeText, type Scope,
} from '../../../.storybook/storyHelpers'
import ReaderSettings from './ReaderSettings'

type SettingsProps = ComponentProps<typeof ReaderSettings>

function StatefulSettings(props: SettingsProps) {
  const [opened, setOpened] = useState(props.opened)
  const [prefs, setPrefs] = useState(props.prefs)
  const [selection, setSelection] = useState(props.selection)
  const [incognito, setIncognito] = useState(props.incognito)
  return (
    <ReaderSettings
      {...props}
      opened={opened} onOpenedChange={(v) => { props.onOpenedChange(v); setOpened(v) }}
      prefs={prefs} onPrefs={(p) => { props.onPrefs(p); setPrefs((c) => ({ ...c, ...p })) }}
      selection={selection} onSelection={(v) => { props.onSelection(v); setSelection(v) }}
      incognito={incognito} onIncognito={(v) => { props.onIncognito(v); setIncognito(v) }}
    />
  )
}

const meta = {
  component: ReaderSettings,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen' },
  args: {
    opened: true, onOpenedChange: fn(), manifest: chapters[1132], prefs: mangaPrefs, onPrefs: fn(),
    autoLayout: false, selection: 'auto', onSelection: fn(), source: 'Profile', autoProfileId: 1,
    profiles: readingProfiles, incognito: false, onIncognito: fn(), previewSrc: pageImage(1132, 6),
  },
  render: (args) => <StatefulSettings {...args} />,
  decorators: [(Story) => <div className="reader-root"><div className="reader-bar reader-bar-bottom" data-visible="true"><Group justify="flex-end" px="md" h="100%"><Story /></Group></div></div>],
} satisfies Meta<typeof ReaderSettings>

export default meta
type Story = StoryObj<typeof meta>
type User = Parameters<NonNullable<Story['play']>>[0]['userEvent']

const clickGroup = async (b: Scope, u: User, group: string, label: string) => {
  const g = within(await b.findByRole('radiogroup', { name: group }))
  await u.click(g.getByText(label))
  return g
}
const vis = (b: Scope, role: string, name: string | RegExp) => waitFor(() => expect(b.getByRole(role, { name })).toBeVisible())
const visText = (b: Scope, text: string | RegExp) => waitFor(() => expect(b.getByText(text)).toBeVisible())
const expectScope = (el: HTMLElement, text: string) => waitFor(() => expect(el.ownerDocument.querySelector('.reader-settings-scope')).toHaveTextContent(text))

const story = (
  run: (ctx: { b: Scope; args: SettingsProps; u: User; el: HTMLElement; c: Scope }) => Promise<void>,
  args?: Partial<SettingsProps>,
  parameters?: Story['parameters'],
): Story => ({
  ...(args ? { args } : {}), ...(parameters ? { parameters } : {}),
  play: ({ args: a, canvas: c, canvasElement: el, userEvent: u }) => run({ b: bodyOf(el), args: a, u, el, c }),
})

export const Default: Story = story(async ({ b, args, u }) => {
  await vis(b, 'button', 'Reading profile: Auto (Manga)')
  await clickRole(b, u, 'radio', 'Double'); await calledWith(args.onPrefs, { mode: 'double' })
  await isChecked(b, 'radio', 'Double'); await noRole(b, 'button', /^Wide pages/)
  for (const [name, patch] of [['Sepia', { filter: 'sepia' }], ['Left to right', { direction: 'ltr' }], ['Fit width', { fit: 'width' }]] as const) {
    await clickRole(b, u, 'radio', name); await calledWith(args.onPrefs, patch)
  }
})

export const IncognitoToggle: Story = story(async ({ b, args, u }) => {
  const toggle = await b.findByRole('button', { name: 'Incognito' })
  await waitFor(() => expect(toggle).toHaveAttribute('aria-pressed', 'false'))
  await u.click(toggle); await calledWith(args.onIncognito, true)
  await waitFor(() => expect(b.getByRole('button', { name: 'Incognito' })).toHaveAttribute('aria-pressed', 'true'))
})

export const OpensFromTheGear: Story = story(async ({ b, args, u, c }) => {
  await noRole(b, 'radiogroup', 'Layout')
  await clickBtn(c, u, 'Reader settings'); await calledWith(args.onOpenedChange, true)
  await vis(b, 'radiogroup', 'Layout')
}, { opened: false })

export const EscapeStepsBackThenCloses: Story = story(async ({ b, args, u }) => {
  await clickBtn(b, u, /^While reading/)
  await b.findByRole('button', { name: /^Back/ })
  await waitFor(() => expect(b.getByRole('button', { name: /^Back/ })).toHaveFocus())
  await u.keyboard('{Escape}')
  await b.findByRole('radiogroup', { name: 'Layout' }); await vis(b, 'radiogroup', 'Layout')
  await waitFor(() => expect(b.getByRole('button', { name: /^While reading/ })).toHaveFocus())
  await expect(args.onOpenedChange).not.toHaveBeenCalled()
  await u.keyboard('{Escape}'); await calledWith(args.onOpenedChange, false)
})

export const WhileReading: Story = story(async ({ b, args, u }) => {
  const row = await b.findByRole('button', { name: /^While reading/ })
  const before = row.textContent
  await u.click(row); await seeRole(b, 'button', /^Tap zones\s*Sides$/)
  await clickRole(b, u, 'switch', /Show page number/); await calledWith(args.onPrefs, { showPageNumber: false })
  await noRole(b, 'switch', /Skip recaps/); await clickBtn(b, u, /^Back/)
  await waitFor(() => expect(b.getByRole('button', { name: /^While reading/ }).textContent).not.toBe(before))
})

export const Chapters: Story = story(async ({ b, args, u }) => {
  await clickBtn(b, u, /^Chapters/)
  await clickRole(b, u, 'switch', /Skip recaps/); await calledWith(args.onPrefs, { autoSkipRecap: true })
  await visText(b, '2 pages hidden in this chapter')
  await clickBtn(b, u, 'Show'); await waitFor(() => expect(args.hiddenCredits?.onShow).toHaveBeenCalled())
  await noRole(b, 'switch', /Show page number/)
}, { prefs: { ...mangaPrefs, hideCredits: true }, hiddenCredits: { count: 2, cut: false, onShow: fn() } })

export const ChaptersWithOnlyACut: Story = story(async ({ b, args, u }) => {
  await clickBtn(b, u, /^Chapters/); await seeText(b, 'End of the last page hidden in this chapter')
  await clickBtn(b, u, 'Show'); await waitFor(() => expect(args.hiddenCredits?.onShow).toHaveBeenCalled())
}, { prefs: { ...webtoonPrefs, hideCredits: true }, hiddenCredits: { count: 0, cut: true, onShow: fn() } })

export const ChaptersWithPagesAndACut: Story = story(async ({ b, u }) => {
  await clickBtn(b, u, /^Chapters/)
  await expect(await b.findByText('1 page and the end of the last page hidden in this chapter')).toBeInTheDocument()
}, { prefs: { ...webtoonPrefs, hideCredits: true }, hiddenCredits: { count: 1, cut: true, onShow: fn() } })

export const PageLook: Story = story(async ({ b, args, u }) => {
  await clickBtn(b, u, /^Page look\s*Dark$/)
  await clickGroup(b, u, 'Background', 'OLED black'); await calledWith(args.onPrefs, { background: '#000000' })
  await clickRole(b, u, 'switch', /Crop borders/); await calledWith(args.onPrefs, { cropBorders: true })
  await clickBtn(b, u, /^Back/); await vis(b, 'button', /^Page look\s*OLED black, cropped$/)
})

export const PageLookAuto: Story = story(async ({ b, args, u }) => {
  await clickBtn(b, u, /^Page look\s*Dark$/)
  for (const [label, background] of [['White', '#ffffff'], ['Grey', '#8c8c90'], ['Auto', 'auto']] as const) {
    await clickGroup(b, u, 'Background', label); await calledWith(args.onPrefs, { background })
  }
})

export const WidePages: Story = story(async ({ b, args, u }) => {
  await clickBtn(b, u, /^Wide pages\s*Whole$/)
  await clickGroup(b, u, 'Wide pages', 'Split'); await calledWith(args.onPrefs, { splitWide: 'split' })
})

export const ProfileDropdown: Story = story(async ({ b, args, u, el }) => {
  await expectScope(el, 'Changes apply to the Manga profile and every series using it.')
  await clickBtn(b, u, 'Reading profile: Auto (Manga)'); await vis(b, 'radiogroup', 'Layout')
  await clickRole(b, u, 'menuitemradio', 'Night reading'); await calledWith(args.onSelection, 3)
  await waitFor(() => noRole(b, 'menuitemradio', 'Night reading'))
  await expect(args.onOpenedChange).not.toHaveBeenCalled()
})

export const EscapeClosesTheProfileListFirst: Story = story(async ({ b, args, u }) => {
  await clickBtn(b, u, 'Reading profile: Auto (Manga)'); await vis(b, 'menuitemradio', 'Night reading')
  await u.keyboard('{Escape}')
  await waitFor(() => noRole(b, 'menuitemradio', 'Night reading'))
  await vis(b, 'radiogroup', 'Layout'); await expect(args.onOpenedChange).not.toHaveBeenCalled()
})

export const SeriesOverride: Story = story(async ({ b, el }) => {
  await vis(b, 'button', 'Reading profile: Just this series'); await expectScope(el, 'Changes apply to this series only.')
}, { selection: 'series', source: 'Series' })

export const GlobalDefaults: Story = story(async ({ b, el }) => {
  await vis(b, 'button', 'Reading profile: Auto (my defaults)'); await expectScope(el, 'Changes apply to your reader defaults.')
}, { selection: 'auto', source: 'Global', autoProfileId: null })

export const EnhanceOn: Story = story(async ({ b, args, u }) => {
  await clickBtn(b, u, /^Enhance\s*Always, Balanced$/)
  const level = await b.findByRole('radiogroup', { name: 'Enhance' })
  await waitFor(() => expect(within(level).getByLabelText('Always')).toBeChecked())
  await noRole(b, 'radiogroup', 'While the server works')

  await clickBtn(b, u, /^Method\s*Balanced$/); await seeRole(b, 'radio', /^Light/)
  await waitFor(() => expect(b.getByRole('radio', { name: /^Balanced/ })).toHaveAttribute('aria-checked', 'true'))
  await isEnabled(b, 'radio', /SPAN-S/)
  const dl = b.getByRole('radio', { name: /Real-ESRGAN/ })
  await waitFor(() => expect(dl).toBeDisabled()); await visText(within(dl), 'Downloading')

  await clickRole(b, u, 'radio', /SPAN-S/)
  await calledWith(args.onPrefs, { enhanceMethod: 'server:span-s', enhanceMethodPicked: true })
  await waitFor(() => expect(b.getByRole('button', { name: /^Method/ })).toHaveFocus())
}, { prefs: { ...mangaPrefs, enhance: 'always', enhanceMethod: 'a4k-m' } }, { realMotion: true })

export const EnhanceServerFallback: Story = story(async ({ b, args, u }) => {
  await clickBtn(b, u, /^Enhance\s*Always, SPAN-S$/)
  const fb = within(await b.findByRole('radiogroup', { name: 'While the server works' }))
  await waitFor(() => expect(fb.getByLabelText('Balanced')).toBeChecked())
  await clickText(fb, u, 'Strong'); await calledWith(args.onPrefs, { enhanceFallback: 'a4k-a' })
  await clickText(fb, u, 'None'); await calledWith(args.onPrefs, { enhanceFallback: 'off' })
  const prog = within(await b.findByRole('radiogroup', { name: 'Upscale progress' }))
  await waitFor(() => expect(prog.getByLabelText('Line')).toBeChecked())
  await clickText(prog, u, 'Hidden'); await calledWith(args.onPrefs, { enhanceProgress: 'off' })
}, { prefs: { ...mangaPrefs, enhance: 'always', enhanceMethod: 'server:span-s', enhanceFallback: 'a4k-m' } })

export const EnhanceOffHidesMethod: Story = story(async ({ b, args, u }) => {
  await clickBtn(b, u, /^Enhance\s*Off$/)
  const level = within(await b.findByRole('radiogroup', { name: 'Enhance' }))
  await waitFor(() => expect(level.getByLabelText('Off')).toBeChecked()); await noRole(b, 'button', /^Method/)
  await clickText(level, u, 'Auto'); await calledWith(args.onPrefs, { enhance: 'auto' }); await vis(b, 'button', /^Method/)
})

export const EnhanceSkippedForVolume: Story = story(async ({ b, args, u }) => {
  await clickBtn(b, u, /^Enhance\s*Off for this chapter$/); await visText(b, 'Off for this chapter because of its quality.')
  await clickBtn(b, u, /^Don't enhance/); await clickRole(b, u, 'checkbox', 'Volume'); await calledWith(args.onPrefs, { enhanceSkipTiers: [] })
  await clickBtn(b, u, /^Back/); await waitFor(() => noText(b, 'Off for this chapter because of its quality.'))
}, { manifest: { ...chapters[1132], tier: 'volume' }, prefs: { ...mangaPrefs, enhance: 'always' } })

export const EnhanceSavedServerModelGone: Story = story(async ({ b, u }) => {
  await clickBtn(b, u, /^Enhance/); await clickBtn(b, u, /^Method\s*Real-ESRGAN$/)
  const gone = await b.findByRole('radio', { name: /Real-ESRGAN/ })
  await waitFor(() => expect(gone).toBeDisabled()); await visText(within(gone), 'Not available')
  await noRole(b, 'radio', /SPAN-S/)
}, {
  prefs: { ...mangaPrefs, enhance: 'always', enhanceMethod: 'server:realesrgan-av3' },
  manifest: makeManifest({ ...chapters[1132], enhanceServer: { enabled: false, models: [] } }),
}, { realMotion: true })

export const OriginalFitShowsScale: Story = story(async ({ b }) => { await visText(b, 'Scale (150%)') }, { prefs: { ...mangaPrefs, fit: 'original', scale: 150 } })

export const ContinuousPickedByDetection: Story = story(async ({ b }) => {
  await visText(b, "Continuous, because this chapter's pages are very tall."); await isChecked(b, 'radio', 'Continuous')
}, { prefs: webtoonPrefs, autoLayout: true, manifest: chapters[3040], autoProfileId: 2 })

export const DimmedNoPreview: Story = story(async ({ b }) => {
  await waitFor(() => expect(b.getByRole('slider', { name: 'Brightness' })).toHaveAttribute('aria-valuenow', '70'))
  await isChecked(b, 'radio', 'Gray')
}, { prefs: { ...mangaPrefs, dim: 30, filter: 'grayscale' }, previewSrc: undefined })

export const Phone: Story = phoneViewport

export const TapZoneLayouts: Story = story(async ({ b, args, u, el }) => {
  await clickBtn(b, u, /^While reading/); await b.findByRole('button', { name: /^Tap zones/ })
  await expect(args.onTapZonesShown).not.toHaveBeenCalledWith(true)
  await clickBtn(b, u, /^Tap zones/); await waitFor(() => expect(args.onTapZonesShown).toHaveBeenLastCalledWith(true))
  await expect(el.ownerDocument.querySelector('.reader-tap-preview')).toBeNull()
  await clickGroup(b, u, 'Tap zone layout', 'Kindle'); await calledWith(args.onPrefs, { tapLayout: 'kindle' })
  await visText(b, /Most of the page goes forward/)
  await clickRole(b, u, 'switch', /Swap back and forward/); await calledWith(args.onPrefs, { tapInvert: true })
  await clickRole(b, u, 'switch', /Tap zones/); await waitFor(() => noRole(b, 'radiogroup', 'Tap zone layout'))
  await waitFor(() => expect(args.onTapZonesShown).toHaveBeenLastCalledWith(false))
  await clickBtn(b, u, /^Back/); await seeRole(b, 'button', /^Tap zones\s*Off$/)
}, { onTapZonesShown: fn() })

export const TapZonesContinuous: Story = story(async ({ b, u }) => {
  await clickBtn(b, u, /^While reading/); await clickBtn(b, u, /^Tap zones/)
  await visText(b, /a band at the top goes back/)
  await isDisabled(b, 'radio', 'Kindle'); await isEnabled(b, 'slider', 'Zone size')
}, { prefs: { ...mangaPrefs, mode: 'vertical', tapZones: true } })
