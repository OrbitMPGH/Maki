import { textPlay, type Meta, type StoryObj } from '@sb/storyHelpers'
import { ReadTrackingEmpty } from './ReadTrackingEmpty'

const meta = { component: ReadTrackingEmpty, tags: ['ai-generated'], parameters: { layout: 'padded' } } satisfies Meta<typeof ReadTrackingEmpty>
export default meta
export const Default: StoryObj<typeof meta> = { play: textPlay('No reading tracked yet') }
