import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { getFail, getHang, getJson } from '../../../.storybook/mocks/api'
import { customRails, homePage } from '../../../.storybook/mocks/home'
import { bodyOf, clickBtn, clickRole, dialogOf, noRole, seeRole, seeRoles, seeText, textPlay, type Scope } from '../../../.storybook/storyHelpers'
import { AddRailButton, CustomRailSection } from './CustomRailSection'

const meta = {
  component: CustomRailSection, tags: ['ai-generated'], args: { rail: customRails[0], limit: 20, onOpen: fn() },
  parameters: { layout: 'padded', msw: homePage() },
} satisfies Meta<typeof CustomRailSection>
export default meta
type Story = StoryObj<typeof meta>

const itemsResp = (body: Record<string, unknown>) => ({ msw: homePage(getJson('/rails/:id/items', body)) })
const menuStory = (play: (body: Scope, user: Parameters<NonNullable<Story['play']>>[0]['userEvent']) => Promise<unknown>, args?: Story['args']): Story => ({
  ...(args ? { args } : {}),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await clickBtn(canvas, userEvent, 'Rail options')
    await play(bodyOf(canvasElement), userEvent)
  },
})

export const LibrarySource: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { level: 2, name: 'Unread favourites' })).toBeVisible()
    await seeRole(canvas, 'link', /Summer at Shiokaze Station|Shiokaze/)
  },
}
export const RecommendationsSource: Story = {
  args: { rail: customRails[1] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { level: 2, name: 'Cozy picks' })).toBeVisible()
    await waitFor(() => expect(canvas.getAllByRole('button', { name: /View and add/ })).not.toHaveLength(0))
  },
}
export const CatalogueSource: Story = {
  args: { rail: customRails[2] },
  play: async ({ args, canvas, userEvent }) => {
    await userEvent.click((await canvas.findAllByRole('button', { name: /View and add Hollow Orchard Postman/ }))[0])
    await expect(args.onOpen).toHaveBeenCalledOnce()
  },
}
export const Loading: Story = {
  parameters: { msw: homePage(getHang('/rails/:id/items')) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { level: 2, name: 'Unread favourites' })).toBeVisible()
    await noRole(canvas, 'button', 'Show more')
  },
}
export const NothingMatches: Story = {
  parameters: itemsResp({ source: 'library', items: [], seriesIds: [] }),
  play: async ({ canvas }) => { await seeText(canvas, 'Nothing matches this rail right now'); await noRole(canvas, 'button', 'Show more') },
}
export const NeedsLocalDatabase: Story = {
  args: { rail: customRails[2] },
  parameters: itemsResp({ source: 'catalogue', items: [], seriesIds: [], unavailable: 'catalogue' }),
  play: textPlay(/needs the local MangaBaka database/),
}
export const SavedFilterDeleted: Story = {
  args: { rail: { ...customRails[0], spec: { source: 'library', libraryFilterId: 99 } } },
  parameters: itemsResp({ source: 'library', items: [], seriesIds: [], unavailable: 'filterDeleted' }),
  play: async ({ canvas }) => { await seeText(canvas, /saved Library filter this rail showed was deleted/); await noRole(canvas, 'button', 'Show more') },
}
export const LoadFailed: Story = {
  parameters: { msw: homePage(getFail('/rails/:id/items')) },
  play: async ({ canvas }) => {
    await seeText(canvas, /couldn't load this rail/i)
    await seeRole(canvas, 'button', 'Retry')
    await noRole(canvas, 'button', 'Show more')
  },
}
export const OptionsMenu = menuStory(async (b) => { await seeRoles(b, 'menuitem', 'Edit', 'Duplicate'); await noRole(b, 'menuitem', 'Copy to Discover') })
export const CatalogueMenuOffersCopyToDiscover = menuStory((b) => seeRole(b, 'menuitem', 'Copy to Discover'), { rail: customRails[2] })
export const EditOpensEditor = menuStory(async (b, u) => { await clickRole(b, u, 'menuitem', 'Edit'); await seeRole(b, 'dialog', 'Edit rail') })
export const DeleteAsksFirst = menuStory(async (b, u) => { await clickRole(b, u, 'menuitem', 'Delete'); await seeRole(b, 'dialog', /^Delete the rail .+\?$/) })
export const ShowMoreOpensLibraryGrid: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await clickBtn(canvas, userEvent, 'Show more')
    const d = await dialogOf('Unread favourites', canvasElement)
    await waitFor(() => expect(d.getAllByRole('link').length).toBeGreaterThan(0))
  },
}
export const AddRail: Story = {
  render: () => <AddRailButton placement="home" />,
  play: async ({ canvas, canvasElement, userEvent }) => {
    await clickBtn(canvas, userEvent, 'Add a rail')
    await seeRole(bodyOf(canvasElement), 'dialog', 'New rail')
  },
}
export const AddRailCustomLabel: Story = { render: () => <AddRailButton placement="discover" label="Create a rail" /> }
