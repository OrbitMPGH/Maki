import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn } from 'storybook/test'
import { catalogueItem, discoverPage } from '../../../.storybook/mocks/discover'
import type { WeeklyReason } from '../../api/discoverWeekly'
import type { RecommendationItem } from '../../api/hooks'
import { WhyThisPick } from './WhyThisPick'
import { whyParts } from './whyParts'

const owned: Record<string, number> = { '10001': 1, '10002': 2 }
const onOpen = fn()

/** The panel for a card with these fields, as the window builds it. */
function Panel({ fields, weekly }: { fields: Partial<RecommendationItem>; weekly?: WeeklyReason }) {
  const why = whyParts(catalogueItem(0, fields), weekly)
  if (!why) return null
  return <WhyThisPick why={why} seriesIdFor={(item) => owned[item.providerId] ?? null} onLeave={fn()} onOpen={onOpen} />
}

const meta = {
  title: 'Components/Discover/WhyThisPick',
  component: Panel,
  tags: ['ai-generated'],
  args: { fields: { becauseOfTitle: 'Lanterns Over Kasumi', becauseOfId: '10001', coRecommended: true } },
  beforeEach: () => void onOpen.mockClear(),
  decorators: [(Story) => <div style={{ maxWidth: 360 }}><Story /></div>],
  parameters: { layout: 'padded', msw: discoverPage() },
} satisfies Meta<typeof Panel>

export default meta
type Story = StoryObj<typeof meta>

/** All three parts. */
export const Full: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('link', { name: 'View Lanterns Over Kasumi' })).toBeVisible()
    await expect(canvas.getByText('Similar readers recommend it')).toBeVisible()
  },
}

export const TwoSeries: Story = {
  args: {
    fields: {
      relationKind: 'sequel',
      relatedToTitle: 'Lanterns Over Kasumi',
      relatedToId: '10001',
      coRead: true,
      coReadWithTitle: 'The Ninth Kitchen',
      coReadWithId: '10002',
    },
  },
}

/** A series picked by hand that the library doesn't have opens in the window. */
export const NotInTheLibrary: Story = {
  args: {
    fields: { becauseOfTitle: 'Foxglove Protocol', becauseOfId: '30003', becauseOfThumbUrl: catalogueItem(3).coverUrl },
  },
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'View Foxglove Protocol' }))
    await expect(onOpen).toHaveBeenCalledWith(expect.objectContaining({ providerId: '30003' }))
  },
}

/** A pick from Discover Weekly has only the week's reason. */
export const FromTheWeek: Story = {
  args: { fields: {}, weekly: { key: 'coread', term: null, title: 'The Ninth Kitchen', titleId: '10002' } },
}
