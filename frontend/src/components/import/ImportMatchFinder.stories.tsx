import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { getFail } from '../../../.storybook/mocks/api'
import { bodyOf, calledWith, clickBtn, dialogOf, noText, seeText } from '../../../.storybook/storyHelpers'
import { ImportMatchFinder } from './ImportMatchFinder'

const meta = {
  component: ImportMatchFinder, tags: ['ai-generated'],
  args: { name: 'zz_unsorted_scans_2019', initialQuery: 'Paper Crane', onPick: fn(), onClose: fn() },
} satisfies Meta<typeof ImportMatchFinder>
export default meta
type Story = StoryObj<typeof meta>
const dlg = (el: HTMLElement) => dialogOf(/Find a match for/, el)

export const SearchResults: Story = {
  play: async ({ args, canvasElement, userEvent }) => {
    await userEvent.click(await (await dlg(canvasElement)).findByRole('button', { name: /^Paper Crane Cartel\s?\d{4}$/ }, { timeout: 4000 }))
    await calledWith(args.onPick, expect.objectContaining({ providerId: 'mb-30020' }))
  },
}
export const NothingFound: Story = {
  args: { initialQuery: 'zz nothing like this' },
  play: async ({ canvasElement }) => { await expect(await bodyOf(canvasElement).findByText('Nothing found for that title.', undefined, { timeout: 4000 })).toBeVisible() },
}
export const SearchFails: Story = {
  parameters: { msw: [getFail('/search/metadata', 502, 'MangaBaka did not answer')] },
  play: async ({ canvasElement }) => {
    const body = bodyOf(canvasElement)
    const title = await seeText(body, "Couldn't search for that title")
    await expect(within(title.closest('.callout') as HTMLElement).getByText('MangaBaka did not answer')).toBeVisible()
    await noText(body, 'Nothing found for that title.')
  },
}
async function pasteLink(el: HTMLElement, user: { type: (e: Element, v: string) => Promise<void>; click: (e: Element) => Promise<void> }, value: string) {
  const d = await dlg(el)
  await user.type(await d.findByLabelText(/MangaBaka id, or a MangaBaka/), value)
  await clickBtn(d, user, 'Use')
  return d
}
export const PasteALink: Story = {
  args: { initialQuery: '' },
  play: async ({ args, canvasElement, userEvent }) => {
    await pasteLink(canvasElement, userEvent, 'https://anilist.co/manga/30013')
    await waitFor(() => expect(args.onPick).toHaveBeenCalled())
    await expect(args.onPick.mock.calls[0][0]).toMatchObject({ title: 'Paper Crane Cartel' })
  },
}
export const PastedLinkNotFound: Story = {
  args: { initialQuery: '' },
  play: async ({ canvasElement, userEvent }) => { await seeText(await pasteLink(canvasElement, userEvent, 'nope-999'), 'No series matches that id or link.') },
}
