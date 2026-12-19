import type { ComponentProps } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { useUiSettings, type PageSection } from '../../api/hooks'
import type { CustomRail } from '../../api/customRails'
import { api, cover } from '../../../.storybook/mocks/api'
import { customRails, homePage, homeUi } from '../../../.storybook/mocks/home'
import { bodyOf, calledTimes, clickBtn, clickRole, dialogOf, isChecked, phoneViewport, seeRole, seeText, textPlay, type ClickUser, type Scope } from '../../../.storybook/storyHelpers'
import { HOME_LAYOUT_CONFIG, HOME_SECTION_DEFS } from '../home/homeSectionDefs'
import { LayoutEditLoading, LayoutEditSurface } from './LayoutEditSurface'
import { useLayoutDraft } from './useLayoutDraft'

const layout = homeUi({ rails: [1, 2, 3], off: ['following'] }).homeLayout.sections
type HarnessProps = Omit<ComponentProps<typeof LayoutEditSurface>, 'draft' | 'render' | 'editing' | 'sections'> & { initial: PageSection[] }

function Harness({ initial, rails, ...props }: HarnessProps) {
  const { data } = useUiSettings()
  const draft = useLayoutDraft({ editing: true, saved: initial, config: HOME_LAYOUT_CONFIG, railIds: rails.map((r: CustomRail) => r.id) })
  if (!data || !draft) return <></>
  return (
    <LayoutEditSurface {...props} rails={rails} editing draft={draft} sections={initial} render={(key) =>
      key === 'popular' ? null : (
        <div style={{ display: 'flex', gap: 10 }}>
          {[1, 5, 9, 3, 10, 2].map((id) => <img key={id} src={cover(id)} alt="" width={84} height={126} style={{ borderRadius: 7 }} />)}
          <button type="button">Show more</button>
        </div>
      )
    } />
  )
}

const meta = {
  component: Harness, tags: ['ai-generated'], parameters: { layout: 'padded', msw: homePage() },
  args: { page: 'home', placement: 'home', registry: HOME_SECTION_DEFS, initial: layout, rails: customRails, railLimit: 20, onExit: fn() },
} satisfies Meta<typeof Harness>
export default meta
type Story = StoryObj<typeof meta>

const inDoc = (c: Scope, text: string) => waitFor(() => expect(c.getByText(text)).toBeInTheDocument())
const focusedBtn = (c: Scope, name: string) => waitFor(() => expect(c.getByRole('button', { name })).toHaveFocus())
const openSettings = async (c: Scope, el: HTMLElement, user: ClickUser, name: string) => { await clickBtn(c, user, `Settings for ${name}`); return dialogOf(name, el) }
const leaveOn = (name: 'Done' | 'Cancel'): Story => ({ play: async ({ args, canvas, userEvent }) => { await clickBtn(canvas, userEvent, name); await calledTimes(args.onExit, 1) } })

export const Default: Story = {
  play: async ({ canvas }) => {
    await seeText(canvas, 'Editing layout')
    await seeRole(canvas, 'button', 'Move Recently added')
    await seeRole(canvas, 'region', 'Unread favourites')
    await expect((await canvas.findAllByRole('button', { name: /^Show / }))[0]).toBeVisible()
    await expect((await canvas.findByRole('region', { name: 'Currently popular' })).querySelector('.layout-frame-inner')).toHaveAttribute('data-empty', 'Nothing to show right now')
  },
}
export const SectionsShrinkAndCut: Story = {
  play: async ({ canvas }) => {
    const frame = await canvas.findByRole('region', { name: 'Recently added' })
    await waitFor(() => expect((frame.closest('.layout-frames') as HTMLElement).style.getPropertyValue('--sc')).toBe('0.85'))
    await waitFor(() => expect(Number.parseFloat(frame.querySelector<HTMLElement>('.layout-frame-body')?.style.height ?? '0')).toBeLessThanOrEqual(220))
  },
}
export const ContentIsInert: Story = {
  play: async ({ canvas }) => {
    const body = (await canvas.findByRole('region', { name: 'Recently added' })).querySelector('.layout-frame-body')
    await expect(body).toHaveAttribute('inert')
    await expect(body?.querySelector('button')?.closest('[inert]')).toBe(body)
  },
}
export const ClickOpensSettings: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await clickRole(canvas, userEvent, 'region', 'Continue reading')
    const d = await dialogOf('Continue reading', canvasElement)
    await isChecked(d, 'switch', 'Show this section')
    await expect(d.getByRole('radio', { name: 'Under the hero' })).toBeChecked()
  },
}
export const SettingsButton: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const d = await openSettings(canvas, canvasElement, userEvent, 'Recently added')
    await clickBtn(d, userEvent, /Move/)
    await clickBtn(d, userEvent, 'Top')
    await inDoc(canvas, 'Recently added moved to position 1 of 9')
  },
}
export const KeyboardReorder: Story = {
  play: async ({ canvas, userEvent }) => {
    ;(await canvas.findByRole('button', { name: 'Move Recently added' })).focus()
    await userEvent.keyboard('{ArrowDown}')
    await inDoc(canvas, 'Recently added moved to position 3 of 9')
    await focusedBtn(canvas, 'Move Recently added')
    await userEvent.keyboard('{ArrowDown}')
    await inDoc(canvas, 'Recently added moved to position 4 of 9')
  },
}
export const HideThenDone: Story = {
  play: async ({ args, canvas, canvasElement, userEvent }) => {
    await clickBtn(canvas, userEvent, 'Hide Currently popular')
    await seeText(canvas, '1 change')
    await clickBtn(canvas, userEvent, 'Done')
    await calledTimes(args.onExit, 1)
    await seeText(bodyOf(canvasElement), 'Layout saved')
  },
}
export const DoneWithoutChanges: Story = leaveOn('Done')
export const Cancel: Story = leaveOn('Cancel')

const deletedRails: string[] = []
const addRailStory = (leave: 'Cancel' | 'Done', expectedDeleted: string[]): Story => ({
  parameters: { msw: [http.delete(api('/rails/:id'), ({ params }) => { deletedRails.push(String(params.id)); return new HttpResponse(null, { status: 204 }) }), ...homePage()] },
  play: async ({ args, canvas, canvasElement, userEvent }) => {
    deletedRails.length = 0
    await userEvent.click((await canvas.findAllByRole('button', { name: 'Add a rail' }))[0])
    const editor = await dialogOf('New rail', canvasElement)
    await userEvent.type(editor.getByRole('textbox', { name: 'Name' }), 'Weekend reads')
    await clickBtn(editor, userEvent, 'Add rail')
    await waitFor(() => expect(bodyOf(canvasElement).queryByRole('dialog', { name: 'New rail' })).toBeNull())
    await clickBtn(canvas, userEvent, leave)
    await calledTimes(args.onExit, 1)
    if (expectedDeleted.length) await waitFor(() => expect(deletedRails).toEqual(expectedDeleted))
    else await expect(deletedRails).toEqual([])
  },
})
export const CancelDeletesAddedRail: Story = addRailStory('Cancel', ['90'])
export const DoneKeepsAddedRail: Story = addRailStory('Done', [])

export const HideKeepsFocus: Story = {
  play: async ({ canvas, userEvent }) => {
    ;(await canvas.findByRole('button', { name: 'Hide Currently popular' })).focus()
    await userEvent.keyboard('{Enter}')
    await focusedBtn(canvas, 'Show Currently popular')
    await userEvent.keyboard('{Enter}')
    await focusedBtn(canvas, 'Hide Currently popular')
  },
}
export const EscapeReturnsFocus: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const button = await clickBtn(canvas, userEvent, 'Settings for Recently added')
    await dialogOf(undefined, canvasElement)
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(button).toHaveFocus())
  },
}
export const UnavailableSections: Story = {
  args: { unavailable: (k: string) => (k === 'recommended' || k === 'popular' ? { id: 'story.unavailable', message: 'Needs the local MangaBaka database' } : null) },
  play: async ({ canvas }) => { await waitFor(() => expect(canvas.getAllByText('Needs the local MangaBaka database')).toHaveLength(2)) },
}
export const WithSummariesAndPreviews: Story = {
  args: { summary: (k: string) => (k === 'recent' ? '7 series with new chapters' : null), preview: (k: string) => (k === 'following' ? [1, 5, 9, 3, 10].map((id) => cover(id)) : []) },
  play: textPlay('7 series with new chapters'),
}
export const Phone: Story = {
  ...phoneViewport,
  play: async ({ canvas, canvasElement, userEvent }) => { await seeRole(await openSettings(canvas, canvasElement, userEvent, 'Continue reading'), 'button', 'Move down') },
}
export const WithoutRails: Story = { args: { initial: homeUi().homeLayout.sections, rails: [] } }
export const Loading: Story = { render: () => <LayoutEditLoading onExit={fn()} /> }
export const LoadFailed: Story = {
  render: (args) => <LayoutEditLoading failed onExit={args.onExit} />,
  play: async ({ args, canvas, userEvent }) => { await seeText(canvas, 'The layout could not be loaded.'); await clickBtn(canvas, userEvent, 'Exit editing'); await expect(args.onExit).toHaveBeenCalledOnce() },
}
