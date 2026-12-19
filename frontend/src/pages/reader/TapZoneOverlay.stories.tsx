import '../../styles/reader.css'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect } from 'storybook/test'
import TapZoneOverlay from './TapZoneOverlay'

const meta = {
  component: TapZoneOverlay,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen' },
  args: { prefs: { tapLayout: 'kindle', tapWidth: 33, tapInvert: false, direction: 'rtl' }, vertical: false },
  decorators: [(Story) => <div className="reader-root"><Story /></div>],
} satisfies Meta<typeof TapZoneOverlay>

export default meta
type Story = StoryObj<typeof meta>

export const OnADarkGround: Story = {}

export const OnAWhitePage: Story = {
  decorators: [(Story) => <div className="reader-root" data-ground="light" style={{ background: '#ffffff' }}><Story /></div>],
  play: async ({ canvasElement }) => {
    const arrows = [...canvasElement.querySelectorAll<SVGElement>('.reader-tap-zone svg')]
    await expect(arrows.length).toBeGreaterThan(0)
    const expected = getComputedStyle(canvasElement.querySelector('.reader-tap-zone-name')!).backgroundColor
    for (const arrow of arrows) {
      const chip = getComputedStyle(arrow).backgroundColor
      await expect(chip).not.toBe('rgba(0, 0, 0, 0)')
      await expect(chip).toBe(expected)
    }
  },
}
