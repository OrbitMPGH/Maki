import type { Meta, StoryObj } from '@storybook/react-vite'
import { Button } from '@mantine/core'
import { http, HttpResponse } from 'msw'
import { expect, waitFor } from 'storybook/test'
import { api } from '../../.storybook/mocks/api'
import { chapters } from '../../.storybook/mocks/entry/fixtures'
import { heldPageUrl } from '../pages/reader/pageBlobs'
import { resetWarmChapters, useWarmRead } from './warmChapter'

let asked = 0

function ReadButton({ chapterId, page }: { chapterId: number; page?: number }) {
  return <Button {...useWarmRead(chapterId, { page })}>Read</Button>
}

/** A Read button that loads its chapter's first page while the pointer rests on it. */
const meta = {
  component: ReadButton,
  args: { chapterId: 1132 },
  beforeEach: () => {
    asked = 0
    resetWarmChapters()
    return resetWarmChapters
  },
  parameters: {
    msw: [
      http.get(api('/reader/chapter/:id'), ({ params }) => {
        asked++
        return HttpResponse.json(chapters[Number(params.id)])
      }),
    ],
  },
} satisfies Meta<typeof ReadButton>

export default meta
type Story = StoryObj<typeof meta>

const held = (page: number) => heldPageUrl(`/api/v1/reader/chapter/1132/page/${page}?v=v1`)

export const Resting: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.hover(canvas.getByRole('button', { name: 'Read' }))
    await waitFor(() => expect(asked).toBe(1))
    await waitFor(() => expect(held(5)).toBeDefined())
  },
}
