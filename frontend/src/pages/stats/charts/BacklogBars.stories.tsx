import type { Meta, StoryObj } from '@storybook/react-vite'
import { standingFor } from '../../../../.storybook/mocks/insights'
import { textPlay } from '../../../../.storybook/storyHelpers'
import { Panel } from '../../../components/ui/Panel'
import { BacklogBars } from './BacklogBars'

const top = standingFor('rich').backlog.top
const meta = {
  component: BacklogBars, tags: ['ai-generated'], parameters: { layout: 'padded' },
  decorators: [(Story) => <Panel p="md" style={{ maxWidth: 640 }}><Story /></Panel>], args: { items: top },
} satisfies Meta<typeof BacklogBars>
export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = { play: textPlay('210 left', '11 left') }
export const SingleSeries: Story = { args: { items: top.slice(0, 1) } }
