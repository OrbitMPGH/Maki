import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, within } from 'storybook/test'
import { withMaxWidth } from '../../.storybook/storyHelpers'
import { AnimeCoverageBar } from './AnimeCoverageBar'

const meta = {
  component: AnimeCoverageBar, tags: ['ai-generated'], decorators: [withMaxWidth(720)],
  args: {
    start: 'Vol 1, Chap 1 (S1) / Vol 5, Chap 39 (S2) / Vol 9, Chap 80 (Film + OVA)',
    end: 'Vol 5, Chap 38 (S1) / Vol 9, Chap 79 (S2) / Vol 10, Chap 90 (Film + OVA)',
    totalChapters: 142, readChapter: 40,
  },
} satisfies Meta<typeof AnimeCoverageBar>
export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {}
export const SpansAreNamed: Story = {
  play: async ({ canvas, userEvent }) => {
    const spans = [...(await canvas.findByRole('list', { name: 'Adaptations by chapter' })).querySelectorAll<HTMLElement>('.anime-coverage-span')]
    await expect(spans.length).toBeGreaterThanOrEqual(3)
    for (const s of spans) {
      await expect(s).toHaveAttribute('role', 'listitem')
      await expect(s).toHaveAttribute('tabindex', '0')
      await expect(s.textContent).toMatch(/^.+: ch\. \d+/)
    }
    await userEvent.tab()
    await expect(spans[0]).toHaveFocus()
  },
}
export const ReaderChapterNearTheStart: Story = {
  args: { readChapter: 5 },
  play: async ({ canvas, canvasElement }) => {
    await expect(within(await canvas.findByRole('list', { name: 'Adaptations by chapter' })).getByText('You have read to ch. 5')).toBeInTheDocument()
    await expect(canvasElement.querySelector('.anime-coverage-axis-you')).toBeNull()
  },
}
export const NoProgress: Story = { args: { readChapter: undefined } }
export const ResumeHintHidden: Story = { args: { hideResumeHint: true } }
export const UnknownTotal: Story = { args: { totalChapters: null } }
export const Unparseable: Story = { args: { start: 'Alternate setting with an original ending', end: null } }
