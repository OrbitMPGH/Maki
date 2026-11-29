import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { setA11yPref } from '../../lib/a11yPrefs'
import { AccessibilitySection } from './AccessibilitySection'

const root = () => document.documentElement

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

export const Default: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('radiogroup', { name: 'Text size' })).toBeVisible()
    await expect(canvas.getByRole('switch', { name: 'Larger controls' })).not.toBeChecked()
    await expect(root().dataset.cvd).toBeUndefined()
  },
}

export const HighContrast: Story = {
  play: async ({ canvas, userEvent }) => {
    const group = within(await canvas.findByRole('radiogroup', { name: 'High contrast' }))
    await userEvent.click(group.getByRole('radio', { name: 'On' }))
    await waitFor(() => expect(root().dataset.contrast).toBe('more'))
    await userEvent.click(group.getByRole('radio', { name: 'Off' }))
    await waitFor(() => expect(root().dataset.contrast).toBeUndefined())
  },
}

export const ColourBlindPalette: Story = {
  play: async ({ canvas, userEvent }) => {
    const group = within(await canvas.findByRole('radiogroup', { name: 'Colour-blind palette' }))
    await userEvent.click(group.getByRole('radio', { name: 'Red-green' }))
    await waitFor(() => expect(root().dataset.cvd).toBe('redgreen'))
    await userEvent.click(group.getByRole('radio', { name: 'Blue-yellow' }))
    await waitFor(() => expect(root().dataset.cvd).toBe('blueyellow'))
  },
}

export const TextSize: Story = {
  play: async ({ canvas, userEvent }) => {
    const group = within(await canvas.findByRole('radiogroup', { name: 'Text size' }))
    await userEvent.click(group.getByRole('radio', { name: '150%' }))
    await waitFor(() => expect(root().dataset.textScale).toBe('150'))
    await waitFor(() => expect(getComputedStyle(root()).fontSize).toBe('24px'))
  },
}

export const Switches: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('switch', { name: 'Larger controls' }))
    await userEvent.click(canvas.getByRole('switch', { name: 'Underline links' }))
    await userEvent.click(canvas.getByRole('switch', { name: 'Wider text spacing' }))
    await waitFor(() => {
      expect(root().dataset.targets).toBe('large')
      expect(root().dataset.links).toBe('underline')
      expect(root().dataset.textSpacing).toBe('wide')
    })
  },
}

/** A stored record from an earlier visit shows as the current choices. */
export const SavedChoices: Story = {
  beforeEach: () => {
    setA11yPref('palette', 'blueyellow')
    setA11yPref('toastTiming', 'persist')
    setA11yPref('readableFont', true)
  },
  play: async ({ canvas }) => {
    const timing = within(await canvas.findByRole('radiogroup', { name: 'Notification timing' }))
    await waitFor(() => expect(timing.getByRole('radio', { name: 'Until dismissed' })).toBeChecked())
    await expect(canvas.getByRole('switch', { name: 'Readable font' })).toBeChecked()
    await expect(root().dataset.font).toBe('readable')
  },
}
