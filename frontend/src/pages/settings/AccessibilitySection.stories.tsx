import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { reloadA11yPrefs, setA11yPref, watchSystemA11y } from '../../lib/a11yPrefs'
import themeInit from '../../../public/theme-init.js?raw'
import { AccessibilitySection } from './AccessibilitySection'

const root = () => document.documentElement

const A11Y_KEYS = ['reduceMotion', 'contrast', 'transparency', 'cvd', 'targets', 'links', 'textScale', 'font', 'textSpacing']
const a11yAttributes = () => Object.fromEntries(A11Y_KEYS.map((key) => [key, root().dataset[key]]))
const clearA11yAttributes = () => {
  for (const key of A11Y_KEYS) delete root().dataset[key]
}

const meta = {
  component: AccessibilitySection,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: settingsMsw() },
  decorators: [
    (Story) => (
      <div style={{ maxWidth: 820 }}>
        <Story />
      </div>
    ),
  ],
} satisfies Meta<typeof AccessibilitySection>

export default meta
type Story = StoryObj<typeof meta>

type Play = Pick<Parameters<NonNullable<Story['play']>>[0], 'canvas' | 'userEvent'>
const openPage = async ({ canvas, userEvent }: Play, name: 'Text' | 'Contrast and colour' | 'Controls') =>
  userEvent.click(await canvas.findByRole('button', { name: new RegExp(`^${name}`) }))
const goBack = async ({ canvas, userEvent }: Play) => userEvent.click(canvas.getByRole('button', { name: /^Back/ }))

export const Default: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('button', { name: /^Text.*100%$/ })).toBeVisible()
    await expect(canvas.getByRole('button', { name: /^Contrast and colour.*Match system$/ })).toBeVisible()
    await expect(canvas.getByRole('button', { name: /^Controls.*Standard$/ })).toBeVisible()
    await expect(canvas.queryByRole('radiogroup')).toBeNull()
    await expect(root().dataset.cvd).toBeUndefined()
  },
}

export const HighContrast: Story = {
  play: async ({ canvas, userEvent }) => {
    await openPage({ canvas, userEvent }, 'Contrast and colour')
    const group = within(await canvas.findByRole('radiogroup', { name: 'High contrast' }))
    await userEvent.click(group.getByRole('radio', { name: 'On' }))
    await waitFor(() => expect(root().dataset.contrast).toBe('more'))
    await userEvent.click(group.getByRole('radio', { name: 'Off' }))
    await waitFor(() => expect(root().dataset.contrast).toBeUndefined())
  },
}

export const ColourBlindPalette: Story = {
  play: async ({ canvas, userEvent }) => {
    await openPage({ canvas, userEvent }, 'Contrast and colour')
    const group = within(await canvas.findByRole('radiogroup', { name: 'Colour-blind palette' }))
    await userEvent.click(group.getByRole('radio', { name: 'Red-green' }))
    await waitFor(() => expect(root().dataset.cvd).toBe('redgreen'))
    await userEvent.click(group.getByRole('radio', { name: 'Blue-yellow' }))
    await waitFor(() => expect(root().dataset.cvd).toBe('blueyellow'))
  },
}

export const TextSize: Story = {
  play: async ({ canvas, userEvent }) => {
    await openPage({ canvas, userEvent }, 'Text')
    const group = within(await canvas.findByRole('radiogroup', { name: 'Text size' }))
    await userEvent.click(group.getByRole('radio', { name: '150%' }))
    await waitFor(() => expect(root().dataset.textScale).toBe('150'))
    await waitFor(() => expect(getComputedStyle(root()).fontSize).toBe('24px'))
    await goBack({ canvas, userEvent })
    await expect(await canvas.findByRole('button', { name: /^Text.*150%$/ })).toBeVisible()
  },
}

export const Switches: Story = {
  play: async ({ canvas, userEvent }) => {
    await openPage({ canvas, userEvent }, 'Controls')
    await userEvent.click(await canvas.findByRole('switch', { name: 'Larger controls' }))
    await userEvent.click(canvas.getByRole('switch', { name: 'Underline links' }))
    await expect(canvas.getByRole('link', { name: 'Motion is under Look' })).toBeVisible()
    await goBack({ canvas, userEvent })
    await openPage({ canvas, userEvent }, 'Text')
    await userEvent.click(await canvas.findByRole('switch', { name: 'Wider text spacing' }))
    await waitFor(() => {
      expect(root().dataset.targets).toBe('large')
      expect(root().dataset.links).toBe('underline')
      expect(root().dataset.textSpacing).toBe('wide')
    })
  },
}

/** A choice answers in its own row, and Reset puts the default back. */
export const UndoAndReset: Story = {
  play: async ({ canvas, userEvent }) => {
    await openPage({ canvas, userEvent }, 'Controls')
    await userEvent.click(await canvas.findByText('Underline links'))
    await waitFor(() => expect(root().dataset.links).toBe('underline'))
    await userEvent.click(await canvas.findByRole('button', { name: 'Undo' }))
    await waitFor(() => expect(root().dataset.links).toBeUndefined())
    await goBack({ canvas, userEvent })
    await openPage({ canvas, userEvent }, 'Contrast and colour')
    const palette = within(await canvas.findByRole('radiogroup', { name: 'Colour-blind palette' }))
    await userEvent.click(palette.getByRole('radio', { name: 'Red-green' }))
    await userEvent.click(await canvas.findByRole('button', { name: 'Reset Colour-blind palette' }))
    await waitFor(() => expect(root().dataset.cvd).toBeUndefined())
  },
}

/** At 200% text on a phone-width column, every option stays inside its control instead of clipping. */
export const NarrowAtLargeText: Story = {
  decorators: [
    (Story) => (
      <div style={{ width: 288 }}>
        <Story />
      </div>
    ),
  ],
  beforeEach: () => {
    setA11yPref('textScale', 200)
  },
  play: async ({ canvas, userEvent }) => {
    for (const [page, name] of [['Text', 'Text size'], ['Controls', 'Notification timing']] as const) {
      await openPage({ canvas, userEvent }, page)
      const group = await canvas.findByRole('radiogroup', { name })
      await waitFor(() => {
        const box = group.getBoundingClientRect()
        for (const radio of within(group).getAllByRole('radio')) {
          const label = radio.closest('.mantine-SegmentedControl-control')!.getBoundingClientRect()
          expect(label.right).toBeLessThanOrEqual(box.right + 1)
          expect(label.bottom).toBeLessThanOrEqual(box.bottom + 1)
        }
      })
      await goBack({ canvas, userEvent })
    }
  },
}

/** A choice saved in another tab since this one loaded survives a change made here. */
export const KeepsOtherTabChoices: Story = {
  play: async ({ canvas, userEvent }) => {
    await openPage({ canvas, userEvent }, 'Contrast and colour')
    localStorage.setItem('maki-a11y', JSON.stringify({ textScale: 175 }))
    const group = within(await canvas.findByRole('radiogroup', { name: 'High contrast' }))
    await userEvent.click(group.getByRole('radio', { name: 'On' }))
    await waitFor(() =>
      expect(JSON.parse(localStorage.getItem('maki-a11y') ?? '{}')).toEqual({ contrast: 'on', textScale: 175 }),
    )
    await expect(root().dataset.textScale).toBe('175')
  },
}

/** Another tab saving a choice updates this one. */
export const FollowsOtherTabs: Story = {
  play: async ({ canvas, userEvent }) => {
    await openPage({ canvas, userEvent }, 'Contrast and colour')
    const stop = watchSystemA11y()
    try {
      localStorage.setItem('maki-a11y', JSON.stringify({ palette: 'redgreen' }))
      window.dispatchEvent(new StorageEvent('storage', { key: 'maki-a11y' }))
      await waitFor(() => expect(root().dataset.cvd).toBe('redgreen'))
      const palette = within(await canvas.findByRole('radiogroup', { name: 'Colour-blind palette' }))
      await waitFor(() => expect(palette.getByRole('radio', { name: 'Red-green' })).toBeChecked())
    } finally {
      stop()
    }
  },
}

/** A stored record from an earlier visit shows as the current choices. */
export const SavedChoices: Story = {
  beforeEach: () => {
    setA11yPref('palette', 'blueyellow')
    setA11yPref('toastTiming', 'persist')
    setA11yPref('readableFont', true)
  },
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByRole('button', { name: /^Text.*100% and readable font$/ })).toBeVisible()
    await expect(canvas.getByRole('button', { name: /^Contrast and colour.*Blue-yellow palette$/ })).toBeVisible()
    await openPage({ canvas, userEvent }, 'Controls')
    const timing = within(await canvas.findByRole('radiogroup', { name: 'Notification timing' }))
    await waitFor(() => expect(timing.getByRole('radio', { name: 'Until dismissed' })).toBeChecked())
    await goBack({ canvas, userEvent })
    await openPage({ canvas, userEvent }, 'Text')
    await expect(await canvas.findByRole('switch', { name: 'Readable font' })).toBeChecked()
    await expect(root().dataset.font).toBe('readable')
  },
}

/** public/theme-init.js (before first paint) and the app set the same attributes from one record. */
export const MatchesFirstPaint: Story = {
  play: async () => {
    const before = { ...root().dataset }
    const records = [
      {},
      {
        reduceMotion: 'always',
        contrast: 'on',
        transparency: 'reduce',
        palette: 'redgreen',
        largeTargets: true,
        underlineLinks: true,
        textScale: 175,
        readableFont: true,
        wideSpacing: true,
        toastTiming: 'longer',
      },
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
