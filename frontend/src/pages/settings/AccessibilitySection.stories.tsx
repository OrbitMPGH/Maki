import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import {
  clickRole, isChecked, seeRole, withMaxWidth, withWidth, type ClickUser, type Scope,
} from '../../../.storybook/storyHelpers'
import { reloadA11yPrefs, setA11yPref, watchSystemA11y } from '../../lib/a11yPrefs'
import themeInit from '../../../public/theme-init.js?raw'
import { AccessibilitySection } from './AccessibilitySection'

const root = () => document.documentElement
const A11Y_KEYS = ['reduceMotion', 'contrast', 'transparency', 'cvd', 'targets', 'links', 'textScale', 'font', 'textSpacing']
const a11yAttributes = () => Object.fromEntries(A11Y_KEYS.map((key) => [key, root().dataset[key]]))
const clearA11yAttributes = () => { for (const key of A11Y_KEYS) delete root().dataset[key] }
const pickRadio = async (c: Scope, u: ClickUser, group: string, option: string) =>
  u.click(within(await c.findByRole('radiogroup', { name: group })).getByRole('radio', { name: option }))

const meta = {
  component: AccessibilitySection,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: settingsMsw() },
  decorators: [withMaxWidth(820)],
} satisfies Meta<typeof AccessibilitySection>

export default meta
type Story = StoryObj<typeof meta>

const radioChecks = (group: string, key: string, pairs: [string, string | undefined][]): Story => ({
  play: async ({ canvas, userEvent }) => {
    for (const [opt, expected] of pairs) {
      await pickRadio(canvas, userEvent, group, opt)
      await waitFor(() => expect(root().dataset[key]).toBe(expected))
    }
  },
})

export const Default: Story = {
  play: async ({ canvas }) => {
    await seeRole(canvas, 'radiogroup', 'Text size')
    await isChecked(canvas, 'switch', 'Larger controls', false)
    await expect(root().dataset.cvd).toBeUndefined()
  },
}
export const HighContrast = radioChecks('High contrast', 'contrast', [['On', 'more'], ['Off', undefined]])
export const ColourBlindPalette = radioChecks('Colour-blind palette', 'cvd', [['Red-green', 'redgreen'], ['Blue-yellow', 'blueyellow']])
export const TextSize: Story = {
  play: async ({ canvas, userEvent }) => {
    await pickRadio(canvas, userEvent, 'Text size', '150%')
    await waitFor(() => expect(root().dataset.textScale).toBe('150'))
    await waitFor(() => expect(getComputedStyle(root()).fontSize).toBe('24px'))
  },
}
export const Switches: Story = {
  play: async ({ canvas, userEvent }) => {
    for (const name of ['Larger controls', 'Underline links', 'Wider text spacing']) await clickRole(canvas, userEvent, 'switch', name)
    await waitFor(() => {
      expect(root().dataset.targets).toBe('large')
      expect(root().dataset.links).toBe('underline')
      expect(root().dataset.textSpacing).toBe('wide')
    })
  },
}
export const NarrowAtLargeText: Story = {
  decorators: [withWidth(288)],
  beforeEach: () => { setA11yPref('textScale', 200) },
  play: async ({ canvas }) => {
    for (const name of ['Text size', 'Notification timing']) {
      const group = await canvas.findByRole('radiogroup', { name })
      await waitFor(() => {
        const box = group.getBoundingClientRect()
        for (const radio of within(group).getAllByRole('radio')) {
          const label = radio.closest('.mantine-SegmentedControl-control')!.getBoundingClientRect()
          expect(label.right).toBeLessThanOrEqual(box.right + 1)
          expect(label.bottom).toBeLessThanOrEqual(box.bottom + 1)
        }
      })
    }
  },
}
export const KeepsOtherTabChoices: Story = {
  play: async ({ canvas, userEvent }) => {
    localStorage.setItem('maki-a11y', JSON.stringify({ textScale: 175 }))
    await pickRadio(canvas, userEvent, 'High contrast', 'On')
    await waitFor(() => expect(JSON.parse(localStorage.getItem('maki-a11y') ?? '{}')).toEqual({ contrast: 'on', textScale: 175 }))
    await expect(root().dataset.textScale).toBe('175')
  },
}
export const FollowsOtherTabs: Story = {
  play: async ({ canvas }) => {
    const stop = watchSystemA11y()
    try {
      localStorage.setItem('maki-a11y', JSON.stringify({ palette: 'redgreen' }))
      window.dispatchEvent(new StorageEvent('storage', { key: 'maki-a11y' }))
      await waitFor(() => expect(root().dataset.cvd).toBe('redgreen'))
      await isChecked(within(await canvas.findByRole('radiogroup', { name: 'Colour-blind palette' })), 'radio', 'Red-green')
    } finally {
      stop()
    }
  },
}
export const SavedChoices: Story = {
  beforeEach: () => {
    setA11yPref('palette', 'blueyellow')
    setA11yPref('toastTiming', 'persist')
    setA11yPref('readableFont', true)
  },
  play: async ({ canvas }) => {
    await isChecked(within(await canvas.findByRole('radiogroup', { name: 'Notification timing' })), 'radio', 'Until dismissed')
    await isChecked(canvas, 'switch', 'Readable font')
    await expect(root().dataset.font).toBe('readable')
  },
}
export const MatchesFirstPaint: Story = {
  play: async () => {
    const before = { ...root().dataset }
    const records = [
      {},
      { reduceMotion: 'always', contrast: 'on', transparency: 'reduce', palette: 'redgreen', largeTargets: true, underlineLinks: true, textScale: 175, readableFont: true, wideSpacing: true, toastTiming: 'longer' },
      { contrast: 'off', palette: 'blueyellow', textScale: 125 },
      { palette: 'purple', textScale: 130, largeTargets: 'yes', contrast: 'loud' },
    ]
    try {
      for (const record of records) {
        localStorage.setItem('maki-a11y', JSON.stringify(record))
        clearA11yAttributes()
        new Function(themeInit)()
        const firstPaint = a11yAttributes()
        clearA11yAttributes()
        reloadA11yPrefs()
        await expect(a11yAttributes()).toEqual(firstPaint)
      }
    } finally {
      for (const key of Object.keys(root().dataset)) delete root().dataset[key]
      Object.assign(root().dataset, before)
      localStorage.removeItem('maki-a11y')
      reloadA11yPrefs()
    }
  },
}
