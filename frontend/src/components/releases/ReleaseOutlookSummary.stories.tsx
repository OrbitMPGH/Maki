import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, userEvent, within } from 'storybook/test'
import { http } from 'msw'
import { api, failWith, neverResolve } from '../../../.storybook/mocks/api'
import { Panel } from '../ui/Panel'
import {
  announcedOutlook,
  expectedOutlook,
  finishedOutlook,
  irregularOutlook,
  lateOutlook,
  mediumOutlook,
  unknownOutlook,
} from '../../../.storybook/mocks/operations/upcoming'
import { ReleaseOutlookSummary, ReleaseOutlookView } from './ReleaseOutlookSummary'

const meta = {
  component: ReleaseOutlookView,
  tags: ['ai-generated'],
  decorators: [
    (Story) => (
      <Panel maw={420}>
        <Story />
      </Panel>
    ),
  ],
  args: { outlook: expectedOutlook },
} satisfies Meta<typeof ReleaseOutlookView>

export default meta
type Story = StoryObj<typeof meta>

export const Expected: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/^Likely /)).toBeVisible()
    await expect(await canvas.findByText('High confidence')).toBeVisible()
    await expect(await canvas.findByText(/Usually every 7 days/)).toBeVisible()
    await expect(await canvas.findByText(/Checked every 2 hours/)).toBeVisible()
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
    await expect(await canvas.findByText(/^Later than expected\. Maki guessed /)).toBeVisible()
  },
}

export const Irregular: Story = {
  args: { outlook: irregularOutlook },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Releases too irregularly to estimate.')).toBeVisible()
    await expect(canvas.queryByText(/confidence/)).toBeNull()
  },
}

export const NoHistoryYet: Story = {
  args: { outlook: unknownOutlook },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Not enough release history for an estimate yet.')).toBeVisible()
  },
}

export const NotChecked: Story = {
  args: { outlook: finishedOutlook },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/Not checked for new chapters/)).toBeVisible()
  },
}

export const NotCheckedFinished: Story = {
  args: { outlook: finishedOutlook, idleReason: 'finished' },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { name: 'Release' })).toBeVisible()
    await expect(await canvas.findByText('Finished, nothing more to come.')).toBeVisible()
  },
}

export const NotCheckedNoSource: Story = {
  args: { outlook: finishedOutlook, idleReason: 'noSource' },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Not checked for new chapters: no source is switched on.')).toBeVisible()
  },
}

/** The series page's wrapper, fetching from `/series/:id/outlook`. */
export const Fetched: StoryObj<typeof ReleaseOutlookSummary> = {
  render: () => <ReleaseOutlookSummary seriesId={1} />,
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/MANGA Plus has it scheduled for/)).toBeVisible()
  },
}

export const FetchLoading: StoryObj<typeof ReleaseOutlookSummary> = {
  parameters: { msw: [http.get(api('/series/:id/outlook'), () => neverResolve())] },
  render: () => <ReleaseOutlookSummary seriesId={1} />,
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Next chapter')).toBeVisible()
  },
}

export const FetchFailed: StoryObj<typeof ReleaseOutlookSummary> = {
  parameters: { msw: [http.get(api('/series/:id/outlook'), () => failWith(500))] },
  render: () => <ReleaseOutlookSummary seriesId={1} />,
  play: async ({ canvas }) => {
    await expect(await canvas.findByText("Couldn't load the release outlook")).toBeVisible()
    await expect(canvas.getByRole('button', { name: 'Retry' })).toBeVisible()
  },
}
