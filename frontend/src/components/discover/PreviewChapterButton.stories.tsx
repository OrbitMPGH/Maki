import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failApi } from '../../../.storybook/mocks/api'
import { discoverPage, previewFailed, previewFetching } from '../../../.storybook/mocks/discover'
import { pastTheClaimWindow, toastsSaying } from '../../../.storybook/mocks/toasts'
import { calledTimes, clickBtn, rolePlay, seeRole, seeText, withMaxWidth, type Scope } from '../../../.storybook/storyHelpers'
import { PreviewChapterButton } from './PreviewChapterButton'

const meta = {
  component: PreviewChapterButton, tags: ['ai-generated'], args: { providerId: '30000', title: 'The Salt Cartographer', onRead: fn() },
  decorators: [withMaxWidth(320)], parameters: { layout: 'padded', msw: discoverPage() },
} satisfies Meta<typeof PreviewChapterButton>
export default meta
type Story = StoryObj<typeof meta>
const previewRoutes = (build: (id: string) => unknown) => discoverPage(
  http.post(api('/preview/:id'), ({ params }) => HttpResponse.json(build(String(params.id)) as never)),
  http.get(api('/preview/:id'), ({ params }) => HttpResponse.json(build(String(params.id)) as never)),
)
const clickStory = (msw: Story['parameters'] | undefined, check: (c: Scope, onRead: unknown) => Promise<unknown>): Story => ({
  ...(msw ? { parameters: msw } : {}), play: async ({ args, canvas, userEvent }) => { await clickBtn(canvas, userEvent, 'Preview first chapter'); await check(canvas, args.onRead) },
})
export const Idle: Story = { play: rolePlay('button', 'Preview first chapter') }
export const ReadyOpensReader = clickStory(undefined, (_, onRead) => calledTimes(onRead, 1))
export const Downloading = clickStory({ msw: previewRoutes(previewFetching) }, (c) => seeText(c, /Downloading, 3 of 8 pages/))
export const NoSourceFound = clickStory({ msw: previewRoutes(previewFailed) }, async (c) => {
  await seeText(c, 'No source could serve the first chapter.')
  await seeRole(c, 'button', 'Try the preview again')
})
export const StartRejected = clickStory({ msw: discoverPage(failApi('post', '/preview/:id', 503, 'Preview downloads are switched off')) }, async (c) => {
  await seeText(c, 'Preview downloads are switched off')
  await pastTheClaimWindow()
  await expect(toastsSaying('Preview downloads are switched off')).toHaveLength(0)
})
