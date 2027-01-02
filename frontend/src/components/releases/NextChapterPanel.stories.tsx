import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, userEvent, within } from 'storybook/test'
import { http } from 'msw'
import { api, failWith, neverResolve } from '../../../.storybook/mocks/api'
import {
  announcedOutlook,
  burstsOutlook,
  expectedOutlook,
  finishedOutlook,
  irregularOutlook,
  lateOutlook,
  mediumOutlook,
  quietOutlook,
  unknownOutlook,
} from '../../../.storybook/mocks/operations/upcoming'
import { NextChapterPanel, NextChapterView } from './NextChapterPanel'

const running = { status: 'Ongoing', totalChapters: null, year: 2021 } as const
const finished = { status: 'Completed', totalChapters: 203, year: 2019 } as const

const meta = {
  component: NextChapterView,
  tags: ['ai-generated'],
  decorators: [
    (Story) => (
      <div style={{ maxWidth: 420 }}>
        <Story />
      </div>
    ),
  ],
  args: { outlook: expectedOutlook, series: running },
} satisfies Meta<typeof NextChapterView>

export default meta
type Story = StoryObj<typeof meta>

export const Expected: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/^Likely /)).toBeVisible()
    await expect(await canvas.findByText('High confidence')).toBeVisible()
    await expect(await canvas.findByText(/Usually every 7 days/)).toBeVisible()
    await expect(await canvas.findByText(/Ch\. 103 came out on/)).toBeVisible()
    await expect(await canvas.findByText(/Checked every 2 hours/)).toBeVisible()
    // One sentence for the whole line, not a dot at a time.
    await expect(canvas.getByRole('img')).toHaveAccessibleName(/^Release days: \d+ from .* to .*\.$/)
    // Laid out for a narrow and a wide panel, and one of the two shows.
    await expect(canvas.getAllByText('Today').filter((el) => el.checkVisibility())).toHaveLength(1)
  },
}

export const ConfidenceExplained: Story = {
  play: async ({ canvas }) => {
    await userEvent.hover(await canvas.findByText('High confidence'))
    await expect(await within(document.body).findByRole('tooltip')).toHaveTextContent(
      '9 of the last 10 chapters came out inside the window drawn for them.',
    )
  },
}

/** The confidence pill takes keyboard focus, so the reason reaches keyboard and screen reader users too. */
export const ConfidenceFromKeyboard: Story = {
  play: async ({ canvas }) => {
    const pill = await canvas.findByText('High confidence')
    const badge = pill.closest<HTMLElement>('.mantine-Badge-root')!
    await expect(badge).toHaveAccessibleDescription('9 of the last 10 chapters came out inside the window drawn for them.')
    await userEvent.tab()
    await expect(badge).toHaveFocus()
    await expect(await within(document.body).findByRole('tooltip')).toHaveTextContent('9 of the last 10 chapters')
  },
}

export const AnnouncedByTheSource: Story = {
  args: { outlook: announcedOutlook },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/MANGA Plus has it scheduled for/)).toBeVisible()
    await expect(await canvas.findByText(/^Likely /)).toBeVisible()
    await expect(canvas.getByRole('img').querySelector('.release-line-announced')).toBeVisible()
  },
}

export const MediumConfidence: Story = {
  args: { outlook: mediumOutlook },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Medium confidence')).toBeVisible()
    await expect(await canvas.findByText(/Checked every 6 hours/)).toBeVisible()
  },
}

export const RunningLate: Story = {
  args: { outlook: lateOutlook },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Later than expected')).toBeVisible()
  },
}

export const Irregular: Story = {
  args: { outlook: irregularOutlook },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('No steady rhythm')).toBeVisible()
    await expect(await canvas.findByText(/New chapters come 3 to 25 days apart/)).toBeVisible()
    await expect(canvas.queryByText(/confidence/)).toBeNull()
  },
}

export const Bursts: Story = {
  args: { outlook: burstsOutlook },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Comes in bursts')).toBeVisible()
    await expect(await canvas.findByText(/then up to 32 days without one/)).toBeVisible()
  },
}

export const Quiet: Story = {
  args: { outlook: quietOutlook },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Quiet for 9 months')).toBeVisible()
    await expect(canvas.queryByText(/confidence/)).toBeNull()
  },
}

export const NoHistoryYet: Story = {
  args: { outlook: unknownOutlook },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/Not enough release history for an estimate yet\./)).toBeVisible()
  },
}

export const NotChecked: Story = {
  args: { outlook: finishedOutlook },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/Not checked for new chapters/)).toBeVisible()
  },
}

export const NotCheckedFinished: Story = {
  args: { outlook: finishedOutlook, series: finished, idleReason: 'finished' },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { name: 'Release' })).toBeVisible()
    await expect(await canvas.findByText('Finished, nothing more to come')).toBeVisible()
    await expect(canvas.getByText('203 chapters, 2019 to 2024')).toBeVisible()
    await expect(canvas.queryByRole('img')).toBeNull()
  },
}

export const NotCheckedNoSource: Story = {
  args: { outlook: finishedOutlook, idleReason: 'noSource' },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Not checked for new chapters: no source is switched on.')).toBeVisible()
  },
}

export const NotCheckedArchived: Story = {
  args: { outlook: finishedOutlook, idleReason: 'archived' },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Not checked for new chapters: the series is archived.')).toBeVisible()
    await expect(canvas.queryByText(/Next check/)).toBeNull()
  },
}

/** The series page's wrapper, fetching from `/series/:id/outlook`. */
export const Fetched: StoryObj<typeof NextChapterPanel> = {
  render: () => <NextChapterPanel seriesId={1} series={running} ready />,
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/MANGA Plus has it scheduled for/)).toBeVisible()
  },
}

export const FetchLoading: StoryObj<typeof NextChapterPanel> = {
  parameters: { msw: [http.get(api('/series/:id/outlook'), () => neverResolve())] },
  render: () => <NextChapterPanel seriesId={1} series={running} ready />,
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Next chapter')).toBeVisible()
  },
}

export const FetchFailed: StoryObj<typeof NextChapterPanel> = {
  parameters: { msw: [http.get(api('/series/:id/outlook'), () => failWith(500))] },
  render: () => <NextChapterPanel seriesId={1} series={running} ready />,
  play: async ({ canvas }) => {
    await expect(await canvas.findByText("Couldn't load the release outlook")).toBeVisible()
    await expect(canvas.getByRole('button', { name: 'Retry' })).toBeVisible()
  },
}
