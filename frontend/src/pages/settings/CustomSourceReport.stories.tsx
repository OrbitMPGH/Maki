import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect } from 'storybook/test'
import { withMaxWidth, type TextMatch } from '../../../.storybook/storyHelpers'
import { CustomSourceReport } from './CustomSourceReport'

const meta = {
  component: CustomSourceReport,
  tags: ['ai-generated'],
  parameters: { layout: 'padded' },
  decorators: [withMaxWidth(560)],
} satisfies Meta<typeof CustomSourceReport>

export default meta
type Story = StoryObj<typeof meta>

const hasTexts = (...texts: TextMatch[]): Story['play'] => async ({ canvas }) => {
  for (const t of texts) await expect(await canvas.findByText(t)).toBeInTheDocument()
}

export const LockedAndGroups: Story = {
  args: {
    report: {
      passed: true,
      steps: [
        { name: 'series', status: 'ok', error: null, detail: { title: 'Lanterns Over Kessel Bay' } },
        { name: 'chapters', status: 'ok', error: null, detail: { count: 84, unnumbered: 0, locked: 3, groups: ['Tidewater Scans', 'Night Owl TL'] } },
      ],
    },
  },
  play: hasTexts('84 chapters', '3 chapters listed as locked', 'Groups credited: Tidewater Scans, Night Owl TL'),
}
export const SampleChapterLocked: Story = {
  args: {
    report: {
      passed: false,
      steps: [
        { name: 'chapters', status: 'ok', error: null, detail: { count: 12, locked: 1, groups: [] } },
        { name: 'pages', status: 'failed', error: 'The sample chapter is listed as locked. Pick a free chapter as the sample.', detail: null },
        { name: 'image', status: 'skipped', error: null, detail: null },
      ],
    },
  },
  play: hasTexts('Some checks failed', /listed as locked\. Pick a free chapter/),
}
