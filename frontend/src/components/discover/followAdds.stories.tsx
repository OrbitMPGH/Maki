import type { Meta, StoryObj } from '@storybook/react-vite'
import { http, HttpResponse } from 'msw'
import { expect, userEvent, waitFor, within } from 'storybook/test'
import { api, cover, failWith } from '../../../.storybook/mocks/api'
import { onPhone } from '../../../.storybook/phone'
import type { SeriesDto } from '../../api/types'
import type { FollowRow } from '../../lib/followedAddsStore'
import { QueryClient } from '@tanstack/react-query'
import { beginAdd, followAdd, followedAdds, type Follower } from './followAdds'

const phone = onPhone()

/** One toast follows an added series until it can be read. The steps are played on its store, as the live events would. */
const meta = {
  title: 'Discover/Followed add',
  tags: ['ai-generated'],
  parameters: { layout: 'padded', ...phone.parameters },
  globals: phone.globals,
  render: () => <></>,
  beforeEach: () => {
    followedAdds.clear()
    return () => followedAdds.clear()
  },
} satisfies Meta

export default meta
type Story = StoryObj

const ADMIN: Follower = { hearsQueue: true, mayRemove: true, mayStopQueue: true, mayChooseSource: true }
const MEMBER: Follower = { hearsQueue: false, mayRemove: false, mayStopQueue: false, mayChooseSource: false }
const body = () => within(document.body)
const light = { ...phone.globals, background: 'light' }

function add(id: number, title: string, by = ADMIN, patch: Partial<SeriesDto> = {}) {
  const shown = { providerId: `story-${id}`, title, cover: cover(id) }
  followAdd(beginAdd(shown.providerId), { id, monitorNewItems: 'All', ...patch } as SeriesDto, shown, by, new QueryClient())
}
const row = (number: number, status: string, pagesDone = 0): FollowRow => ({
  id: number, chapterId: 100 + number, number: String(number), title: null, release: false, status, pagesDone, pagesTotal: 24,
})
function match(id: number, answers: number, has: number) {
  for (let n = 0; n < 9; n++) followedAdds.source(id, `source-${n}`, 'Searching')
  for (let n = 0; n < answers; n++) followedAdds.source(id, `source-${n}`, n < has ? 'Matched' : 'NoMatch')
}
const TITLE = 'Pandora Hearts'

export const Added: Story = {
  play: async () => {
    add(3, TITLE)
    await body().findByText('Looking for chapters')
    await expect(body().getByText('Added Pandora Hearts')).toBeVisible()
    await expect(body().getByRole('button', { name: 'Undo' })).toBeVisible()
  },
}

export const Matching: Story = {
  play: async () => {
    add(3, TITLE)
    match(3, 5, 3)
    await body().findByText('Found on 3 of 9 sources')
  },
}

export const Waiting: Story = {
  play: async () => {
    add(3, TITLE)
    followedAdds.matchFinished(3, 3)
    followedAdds.queue(3, [row(1, 'Queued')])
    await body().findByText('Waiting in the queue')
  },
}

export const WaitingForSmart: Story = {
  play: async () => {
    add(3, TITLE, ADMIN, { monitorNewItems: 'Smart' })
    followedAdds.matchFinished(3, 3)
    followedAdds.queue(3, [])
    await body().findByText('Waiting for Smart download')
  },
}

export const Downloading: Story = {
  play: async () => {
    add(3, TITLE)
    followedAdds.row(3, row(1, 'Downloading', 15))
    await body().findByText('Downloading Ch. 1')
  },
}

export const Ready: Story = {
  play: async () => {
    add(3, TITLE)
    followedAdds.row(3, row(1, 'Downloading', 15))
    followedAdds.landed(3, { id: 101, number: '1', title: null })
    await body().findByText('Ch. 1 is ready')
    await waitFor(() => expect(body().getByRole('button', { name: 'Read Pandora Hearts' })).toBeVisible())
    await waitFor(() => expect(body().queryByRole('button', { name: 'Undo' })).toBeNull())
  },
}

export const NothingDownloads: Story = {
  play: async () => {
    add(3, TITLE, ADMIN, { monitorNewItems: 'None' })
    followedAdds.matchFinished(3, 3)
    await body().findByText('Nothing downloads by itself')
    await expect(body().getByRole('button', { name: 'Go to series' })).toBeVisible()
  },
}

export const OnlyNewChaptersDownload: Story = {
  play: async () => {
    add(3, TITLE)
    followedAdds.matchFinished(3, 3)
    followedAdds.queue(3, [])
    await body().findByText('Only new chapters download')
    await expect(body().getByRole('button', { name: 'Go to series' })).toBeVisible()
  },
}

export const NoSource: Story = {
  play: async () => {
    add(3, TITLE)
    match(3, 9, 0)
    followedAdds.matchFinished(3, 0)
    await body().findByText('No source has it yet')
    await expect(body().getByRole('button', { name: 'Choose a source' })).toBeVisible()
  },
}

export const DownloadFailed: Story = {
  play: async () => {
    add(3, TITLE)
    followedAdds.matchFinished(3, 3)
    followedAdds.queue(3, [row(1, 'Failed')])
    await body().findByText('The download failed')
  },
}

/** A member who can't remove a series gets the way to it instead of Undo. */
export const ForAMember: Story = {
  play: async () => {
    add(3, TITLE, MEMBER)
    match(3, 5, 3)
    await body().findByText('Found on 3 of 9 sources')
    await expect(body().getByRole('button', { name: 'Go to series' })).toBeVisible()
  },
}

export const SeveralAdds: Story = {
  play: async () => {
    add(3, TITLE)
    add(7, 'Clockwork Tea House')
    add(1, 'Pick Me Up')
    followedAdds.row(7, row(1, 'Downloading', 12))
    await body().findByText('3 series on their way')
    followedAdds.landed(7, { id: 101, number: '1', title: null })
    await body().findByText('2 on their way, 1 ready')
    await waitFor(() => expect(body().getByRole('button', { name: 'Read Clockwork Tea House' })).toBeVisible())
    await waitFor(() => expect(document.querySelectorAll('.maki-follow')).toHaveLength(1))
  },
}

export const SeveralAddsOneWithoutASource: Story = {
  play: async () => {
    add(3, TITLE)
    add(7, 'Clockwork Tea House')
    followedAdds.matchFinished(7, 0)
    await body().findByText('No source has Clockwork Tea House yet')
    await expect(body().getByRole('button', { name: 'Go to Library' })).toBeVisible()
  },
}

export const UndoRefused: Story = {
  parameters: {
    msw: [
      http.get(api('/queue'), () => HttpResponse.json({ items: [], total: 0, page: 1, pageSize: 200 })),
      http.get(api('/series/:id'), () => HttpResponse.json({ id: 3, chapterFileCount: 0 })),
      http.delete(api('/series/:id'), () => failWith(409, 'A download of this series is running.')),
    ],
  },
  play: async () => {
    add(3, TITLE)
    const undo = await body().findByRole('button', { name: 'Undo' })
    await userEvent.click(undo)
    await body().findByText('Undo failed: A download of this series is running.')
    // The same button, so the focus is still on it.
    await waitFor(() => expect(body().getByRole('button', { name: 'Try again' })).toHaveFocus())
  },
}

export const AddedLight: Story = { ...Added, globals: light }
export const MatchingLight: Story = { ...Matching, globals: light }
export const WaitingLight: Story = { ...Waiting, globals: light }
export const WaitingForSmartLight: Story = { ...WaitingForSmart, globals: light }
export const DownloadingLight: Story = { ...Downloading, globals: light }
export const ReadyLight: Story = { ...Ready, globals: light }
export const NothingDownloadsLight: Story = { ...NothingDownloads, globals: light }
export const OnlyNewChaptersDownloadLight: Story = { ...OnlyNewChaptersDownload, globals: light }
export const NoSourceLight: Story = { ...NoSource, globals: light }
export const DownloadFailedLight: Story = { ...DownloadFailed, globals: light }
export const ForAMemberLight: Story = { ...ForAMember, globals: light }
export const SeveralAddsLight: Story = { ...SeveralAdds, globals: light }
export const SeveralAddsOneWithoutASourceLight: Story = { ...SeveralAddsOneWithoutASource, globals: light }
export const UndoRefusedLight: Story = { ...UndoRefused, globals: light }
export const NoSourcePaper: Story = { ...NoSource, globals: { ...phone.globals, background: 'paper' } }
