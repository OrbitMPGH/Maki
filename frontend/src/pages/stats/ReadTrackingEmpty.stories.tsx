import type { Meta, StoryObj } from '@storybook/react-vite'
import { textPlay } from '../../../.storybook/storyHelpers'
import { ReadTrackingEmpty } from './ReadTrackingEmpty'

const meta = { component: ReadTrackingEmpty, tags: ['ai-generated'], parameters: { layout: 'padded' } } satisfies Meta<typeof ReadTrackingEmpty>
export default meta
export const Default: StoryObj<typeof meta> = { play: textPlay('No reading tracked yet') }
