import { useState } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { IconBookmark, IconDownload, IconEye, IconRefresh, IconSearch, IconTag, IconTrash } from '../../lib/icons'
import { expectPicked, pressInBar, selectionBar } from '../../../.storybook/selectionBar'
import { SelectionBar, type SelectionAction, type SelectionBarProps } from './SelectionBar'

const action = (key: string, label: string, icon: SelectionAction['icon'], over: Partial<SelectionAction> = {}): SelectionAction => ({
  key,
  label,
  icon,
  onRun: fn(),
  ...over,
})

const meta = {
  component: SelectionBar,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen' },
  args: {
    open: true,
    label: 'Selected series',
    count: 5,
    all: { label: 'All 89', pressed: false, onToggle: fn() },
    actions: [
      action('search', 'Search missing', IconSearch),
      action('monitoring', 'Monitoring', IconEye),
      action('tags', 'Tags', IconTag),
      action('refresh', 'Refresh', IconRefresh),
    ],
    more: [[action('status', 'Reading status', IconBookmark)]],
    danger: [action('remove', 'Remove', IconTrash)],
    onClose: fn(),
  },
} satisfies Meta<typeof SelectionBar>

export default meta
type Story = StoryObj<typeof meta>

/** Picks out of sight are counted, and the count is the way to see them. */
export const WithHiddenPicks: Story = {
  args: { hidden: 2, onShowPicks: fn() },
  play: async ({ args, canvasElement, userEvent }) => {
    await expectPicked(canvasElement, '5 selected, 2 hidden')
    await userEvent.click(within(await selectionBar(canvasElement)).getByRole('button', { name: '2 hidden' }))
    await expect(args.onShowPicks).toHaveBeenCalledTimes(1)
  },
}

/** Nothing picked: the bar is there, with how to pick where the actions go. */
export const NothingPicked: Story = {
  args: { count: 0 },
  play: async ({ canvasElement }) => {
    const bar = within(await selectionBar(canvasElement))
    await expect(bar.getByText('Click to pick, Shift-click for a run')).toBeVisible()
    await expect(bar.queryByRole('button', { name: 'Remove' })).toBeNull()
  },
}

/** An action that can't run stays in reach, says why and does nothing. */
export const ActionWithAReason: Story = {
  args: { actions: [action('download', 'Download', IconDownload, { reason: 'This series is archived' })], more: [] },
  play: async ({ args, canvasElement, userEvent }) => {
    const button = within(await selectionBar(canvasElement)).getByRole('button', { name: 'Download' })
    await expect(button).toHaveAttribute('aria-disabled', 'true')
    await userEvent.click(button)
    await expect(args.actions[0].onRun).not.toHaveBeenCalled()
  },
}

/** While something runs nothing else starts, and Escape doesn't take the picks away from under it. */
export const Busy: Story = {
  args: {
    busy: true,
    actions: [action('search', 'Search missing', IconSearch, { loading: true }), action('tags', 'Tags', IconTag)],
  },
  play: async ({ args, canvasElement, userEvent }) => {
    const bar = within(await selectionBar(canvasElement))
    await userEvent.click(bar.getByRole('button', { name: 'Tags' }))
    await expect(args.actions[1].onRun).not.toHaveBeenCalled()
    await expect(bar.getByRole('button', { name: 'Done' })).toBeDisabled()
    await userEvent.keyboard('{Escape}')
    await expect(args.onClose).not.toHaveBeenCalled()
  },
}

/** Between the width where four actions fit and the one where the last does too, the menu holds the last one. */
export const TheLastActionStaysInReach: Story = {
  args: { more: [], last: action('archive', 'Archive', IconBookmark) },
  play: async ({ args, canvasElement, userEvent }) => {
    const bar = await selectionBar(canvasElement)
    const room = bar.parentElement!
    for (const width of ['80rem', '68rem', '50rem', '40rem', '25rem']) {
      room.style.width = width
      const inBar = [...bar.querySelectorAll<HTMLElement>('[data-action="archive"]')].some((el) => el.getClientRects().length > 0)
      const menu = [...bar.querySelectorAll<HTMLElement>('.selection-bar-more')].some((el) => el.getClientRects().length > 0)
      await expect({ width, reach: inBar || menu, both: inBar && menu }).toEqual({ width, reach: true, both: false })
    }
    await pressInBar(canvasElement, userEvent, 'Archive')
    await expect(args.last!.onRun).toHaveBeenCalledTimes(1)
  },
}

/** What the width keeps out of the bar leads its menu. */
export const Phone: Story = {
  globals: { viewport: { value: 'mobile1', isRotated: false } },
  parameters: { viewport: { defaultViewport: 'mobile1' } },
  args: { hidden: 2, onShowPicks: fn() },
  play: async ({ args, canvasElement, userEvent }) => {
    const bar = await selectionBar(canvasElement)
    await expect(bar.scrollWidth).toBeLessThanOrEqual(bar.clientWidth)
    for (const button of within(bar).getAllByRole('button').filter((el) => !el.classList.contains('selection-bar-hidden'))) {
      await expect(button.getBoundingClientRect().height).toBeGreaterThanOrEqual(44)
    }
    // Nothing to guess: each action has its word under it.
    for (const word of ['More', 'Remove']) await expect(within(bar).getByText(word)).toBeVisible()
    await pressInBar(canvasElement, userEvent, 'Refresh')
    await expect(args.actions[3].onRun).toHaveBeenCalledTimes(1)
  },
}

function Page(props: SelectionBarProps) {
  const [open, setOpen] = useState(true)
  return (
    <>
      <input aria-label="Search" />
      <SelectionBar
        {...props}
        open={open}
        onClose={(restoreFocus) => {
          props.onClose(restoreFocus)
          setOpen(false)
        }}
      />
    </>
  )
}

/** Escape in a text field is the field's own. Elsewhere it closes the bar, which leaves the page. */
export const EscapeCloses: Story = {
  render: (args) => <Page {...args} />,
  play: async ({ args, canvas, canvasElement, userEvent }) => {
    await selectionBar(canvasElement)
    const field = canvas.getByRole('textbox', { name: 'Search' })
    await userEvent.click(field)
    await userEvent.keyboard('{Escape}')
    await expect(args.onClose).not.toHaveBeenCalled()
    field.blur()
    await userEvent.keyboard('{Escape}')
    await expect(args.onClose).toHaveBeenCalledWith(false)
    await waitFor(() => expect(canvasElement.ownerDocument.querySelector('.selection-bar')).toBeNull())
  },
}
