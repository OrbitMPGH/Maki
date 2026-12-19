import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, userEvent } from 'storybook/test'
import { getFail, getHang } from '../../../.storybook/mocks/api'
import {
  announcedOutlook, expectedOutlook, finishedOutlook, irregularOutlook, lateOutlook, mediumOutlook, unknownOutlook,
} from '../../../.storybook/mocks/operations/upcoming'
import { bodyOf, noText, seeRole, seeText, textPlay, type TextMatch } from '../../../.storybook/storyHelpers'
import { Panel } from '../ui/Panel'
import { ReleaseOutlookSummary, ReleaseOutlookView } from './ReleaseOutlookSummary'

const meta = {
  component: ReleaseOutlookView, tags: ['ai-generated'],
  decorators: [(Story) => <Panel maw={420}><Story /></Panel>], args: { outlook: expectedOutlook },
} satisfies Meta<typeof ReleaseOutlookView>
export default meta
type Story = StoryObj<typeof meta>
type SummaryStory = StoryObj<typeof ReleaseOutlookSummary>

const outlookStory = (args: Meta<typeof ReleaseOutlookView>['args'], ...texts: TextMatch[]): Story => ({ args, play: textPlay(...texts) })
const fetchedStory = (msw: NonNullable<SummaryStory['parameters']>['msw'], play: SummaryStory['play']): SummaryStory => ({
  ...(msw ? { parameters: { msw } } : {}), render: () => <ReleaseOutlookSummary seriesId={1} />, play,
})
const REASON = '9 of the last 10 chapters came out inside the window drawn for them.'

export const Expected: Story = { play: textPlay(/^Likely /, 'High confidence', /Usually every 7 days/, /Checked every 2 hours/) }
export const ConfidenceExplained: Story = {
  play: async ({ canvas }) => {
    await userEvent.hover(await canvas.findByText('High confidence'))
    await expect(await bodyOf().findByRole('tooltip')).toHaveTextContent(REASON)
  },
}
export const ConfidenceFromKeyboard: Story = {
  play: async ({ canvas }) => {
    const badge = (await canvas.findByText('High confidence')).closest<HTMLElement>('.mantine-Badge-root')!
    await expect(badge).toHaveAccessibleDescription(REASON)
    await userEvent.tab()
    await expect(badge).toHaveFocus()
    await expect(await bodyOf().findByRole('tooltip')).toHaveTextContent('9 of the last 10 chapters')
  },
}
export const AnnouncedByTheSource = outlookStory({ outlook: announcedOutlook }, /MANGA Plus has it scheduled for/, /^Likely /)
export const MediumConfidence = outlookStory({ outlook: mediumOutlook }, 'Medium confidence', /Checked every 6 hours/)
export const RunningLate = outlookStory({ outlook: lateOutlook }, /^Later than expected\. Maki guessed /)
export const Irregular: Story = {
  args: { outlook: irregularOutlook },
  play: async ({ canvas }) => { await seeText(canvas, 'Releases too irregularly to estimate.'); await noText(canvas, /confidence/) },
}
export const NoHistoryYet = outlookStory({ outlook: unknownOutlook }, 'Not enough release history for an estimate yet.')
export const NotChecked = outlookStory({ outlook: finishedOutlook }, /Not checked for new chapters/)
export const NotCheckedFinished = outlookStory(
  { outlook: finishedOutlook, idleReason: 'finished' },
  'Not checked for new chapters: the series is finished and every chapter is listed.',
)
export const NotCheckedNoSource = outlookStory(
  { outlook: finishedOutlook, idleReason: 'noSource' },
  'Not checked for new chapters: no source is switched on.',
)
export const Fetched = fetchedStory(undefined, textPlay(/MANGA Plus has it scheduled for/))
export const FetchLoading = fetchedStory([getHang('/series/:id/outlook')], textPlay('Next chapter'))
export const FetchFailed = fetchedStory([getFail('/series/:id/outlook')], async ({ canvas }) => {
  await seeText(canvas, "Couldn't load the release outlook")
  await seeRole(canvas, 'button', 'Retry')
})
