import { type Meta, type StoryObj } from '@sb/storyHelpers'
import { Panel } from '@/components/ui/Panel'
import { ChartSkeleton } from './ChartSkeleton'

const meta = {
  component: ChartSkeleton, tags: ['ai-generated'], parameters: { layout: 'padded' }, decorators: [(Story) => <Panel p="md" style={{ maxWidth: 640 }}><Story /></Panel>], args: { h: 240 },
} satisfies Meta<typeof ChartSkeleton>
export default meta
export const Tall: StoryObj<typeof meta> = {}
