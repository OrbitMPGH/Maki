import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, within } from 'storybook/test'
import { AnimeCoverageBar } from './AnimeCoverageBar'

const meta = {
  component: AnimeCoverageBar,
  tags: ['ai-generated'],
  args: {
    start: 'Vol 1, Chap 1 (S1) / Vol 5, Chap 39 (S2) / Vol 9, Chap 80 (Film + OVA)',
    end: 'Vol 5, Chap 38 (S1) / Vol 9, Chap 79 (S2) / Vol 10, Chap 90 (Film + OVA)',
    totalChapters: 142,
    readChapter: 40,
  },
  decorators: [
    (Story) => (
      <div style={{ maxWidth: 720 }}>
        <Story />
      </div>
    ),
  ],
} satisfies Meta<typeof AnimeCoverageBar>

export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {}

/** Every span is reachable and named, even one too narrow to print its label. */
export const SpansAreNamed: Story = {
  play: async ({ canvas, userEvent }) => {
    const track = await canvas.findByRole('list', { name: 'Adaptations by chapter' })
    const spans = [...track.querySelectorAll<HTMLElement>('.anime-coverage-span')]
    await expect(spans.length).toBeGreaterThanOrEqual(3)
    for (const span of spans) {
      await expect(span).toHaveAttribute('role', 'listitem')
      await expect(span).toHaveAttribute('tabindex', '0')
      await expect(span.textContent).toMatch(/^.+: ch\. \d+/)
    }
    await userEvent.tab()
    await expect(spans[0]).toHaveFocus()
  },
}

/**
 * The reader's chapter is text in the list even where neither visible copy shows: here chapter 5 of
 * 142 is too close to the start for the axis label, and the legend copy is hidden on desktop.
 */
export const ReaderChapterNearTheStart: Story = {
  args: { readChapter: 5 },
  play: async ({ canvas, canvasElement }) => {
    const track = await canvas.findByRole('list', { name: 'Adaptations by chapter' })
    await expect(within(track).getByText('You have read to ch. 5')).toBeInTheDocument()
    await expect(canvasElement.querySelector('.anime-coverage-axis-you')).toBeNull()
  },
}

export const NoProgress: Story = {
  args: { readChapter: undefined },
}

export const ResumeHintHidden: Story = {
  args: { hideResumeHint: true },
}

export const UnknownTotal: Story = {
  args: { totalChapters: null },
}

export const Unparseable: Story = {
  args: { start: 'Alternate setting with an original ending', end: null },
}
