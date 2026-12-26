import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failWith, neverResolve } from '../../.storybook/mocks/api'
import { paletteSeries } from '../../.storybook/mocks/shell/series'
import { ALL_ITEMS } from '../nav'
import CommandPalette from './CommandPalette'

const INPUT_NAME = 'Jump to a series, page or setting…'

const meta = {
  component: CommandPalette,
  tags: ['ai-generated'],
  args: { navItems: ALL_ITEMS },
  parameters: {
    layout: 'centered',
    msw: [http.get(api('/series'), () => HttpResponse.json(paletteSeries))],
  },
} satisfies Meta<typeof CommandPalette>

export default meta
type Story = StoryObj<typeof meta>

export const Closed: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('button', { name: /^Search/ })).toBeVisible()
    await expect(await canvas.findByText('Search')).toBeVisible()
  },
}

export const Opened: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^Search/ }))
    const body = within(canvasElement.ownerDocument.body)
    const input = await body.findByRole('combobox', { name: INPUT_NAME })
    await waitFor(() => expect(input).toHaveFocus())
    // With nothing typed the palette lists every page, Notifications included.
    await waitFor(async () => expect(await body.findByRole('option', { name: /Library/ })).toBeVisible())
    await waitFor(() => expect(body.getAllByRole('option')).toHaveLength(ALL_ITEMS.length + 1))
    await expect(body.getByRole('option', { name: /Notifications/ })).toBeVisible()
  },
}

export const OpenedWithShortcut: Story = {
  play: async ({ canvasElement, userEvent }) => {
    await userEvent.keyboard('{Control>}k{/Control}')
    const body = within(canvasElement.ownerDocument.body)
    await waitFor(async () => expect(await body.findByRole('combobox', { name: INPUT_NAME })).toBeVisible())
  },
}

/** The shortcut still opens the palette while the cursor sits in a text field elsewhere on the page. */
export const OpenedWithShortcutFromField: Story = {
  decorators: [
    (Story) => (
      <>
        <input aria-label="Filter library" />
        <Story />
      </>
    ),
  ],
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('textbox', { name: 'Filter library' }))
    await userEvent.keyboard('{Control>}k{/Control}')
    const body = within(canvasElement.ownerDocument.body)
    await waitFor(async () => expect(await body.findByRole('combobox', { name: INPUT_NAME })).toBeVisible())
  },
}

export const SearchSeries: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^Search/ }))
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.type(await body.findByRole('combobox', { name: INPUT_NAME }), 'moon')
    await waitFor(async () => expect(await body.findByRole('option', { name: /Paper Moon Detective/ })).toBeVisible())
    // The status sits under the title, and the last row hands the text to Add series.
    await expect(await within(await body.findByRole('option', { name: /Paper Moon Detective/ })).findByText('Hiatus')).toBeVisible()
    await expect(await body.findByRole('option', { name: /Search for “moon”/ })).toBeVisible()
  },
}

/** A match through another title shows that title under the shown one, with the match marked. */
export const SearchByOtherTitle: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^Search/ }))
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.type(await body.findByRole('combobox', { name: INPUT_NAME }), '紙の月')
    const option = await body.findByRole('option', { name: /Paper Moon Detective/ })
    await expect(await within(option).findByText('紙の月')).toHaveProperty('tagName', 'MARK')
    await expect(option).toHaveTextContent('紙の月探偵')
  },
}

export const SearchSetting: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^Search/ }))
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.type(await body.findByRole('combobox', { name: INPUT_NAME }), 'appearance')
    await waitFor(() => expect(body.getAllByRole('option').some((o) => /Settings, /.test(o.textContent ?? ''))).toBe(true))
  },
}

export const ArrowKeysMoveSelection: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^Search/ }))
    const body = within(canvasElement.ownerDocument.body)
    const input = await body.findByRole('combobox', { name: INPUT_NAME })
    await userEvent.type(input, 'a')
    const options = await body.findAllByRole('option')
    await waitFor(() => expect(options[0]).toHaveAttribute('aria-selected', 'true'))
    await userEvent.keyboard('{ArrowDown}')
    await waitFor(() => expect(body.getAllByRole('option')[1]).toHaveAttribute('aria-selected', 'true'))
    await userEvent.keyboard('{ArrowUp}{ArrowUp}')
    await waitFor(() => expect(body.getAllByRole('option').at(-1)).toHaveAttribute('aria-selected', 'true'))
  },
}

export const NoSeriesMatch: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^Search/ }))
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.type(await body.findByRole('combobox', { name: INPUT_NAME }), 'zzzqx')
    // A title that is not in the library still gets a way into the Add page.
    const options = await body.findAllByRole('option')
    await waitFor(() => expect(options).toHaveLength(1))
    await waitFor(() => expect(options[0]).toHaveTextContent('Search for “zzzqx”'))
    await waitFor(() => expect(options[0]).toHaveTextContent('Add series'))
  },
}

export const ReaderSeesRequest: Story = {
  parameters: { auth: 'reader' },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^Search/ }))
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.type(await body.findByRole('combobox', { name: INPUT_NAME }), 'zzzqx')
    await waitFor(() => expect(body.getByRole('option', { name: /Search for/ })).toHaveTextContent('Request series'))
  },
}

export const LibraryStillLoading: Story = {
  args: { navItems: [] },
  parameters: { msw: [http.get(api('/series'), () => neverResolve())] },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^Search/ }))
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.type(await body.findByRole('combobox', { name: INPUT_NAME }), 'zzzqx')
    await waitFor(() => expect(canvasElement.ownerDocument.querySelector('[aria-busy]')).not.toBeNull())
    await expect(body.queryByText('No matches')).toBeNull()
  },
}

export const LibraryFailed: Story = {
  parameters: { msw: [http.get(api('/series'), () => failWith(500))] },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^Search/ }))
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.type(await body.findByRole('combobox', { name: INPUT_NAME }), 'lantern')
    await expect(await body.findByText("Couldn't search your library")).toBeVisible()
    await expect(body.getByRole('button', { name: 'Retry' })).toBeVisible()
    await expect(body.queryByText('No matches')).toBeNull()
  },
}

// Notifications has no sidebar item, so it is listed even when the caller passes no pages.
export const NotificationsWithoutNavItems: Story = {
  args: { navItems: [] },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^Search/ }))
    const body = within(canvasElement.ownerDocument.body)
    await waitFor(async () => expect(await body.findByRole('option', { name: /Notifications/ })).toBeVisible())
    await waitFor(() => expect(body.getAllByRole('option')).toHaveLength(1))
  },
}

/** A plain letter bound to search types into a field instead, and Enter bound to it still presses a focused button. */
export const ReboundKeysLeaveTypingAndButtonsAlone: Story = {
  parameters: {
    msw: [
      http.get(api('/series'), () => HttpResponse.json(paletteSeries)),
      http.get(api('/settings/shortcuts'), () => HttpResponse.json({ bindings: { 'app.search': ['j', 'Enter'] } })),
    ],
  },
  decorators: [
    (Story) => (
      <>
        <input aria-label="Filter library" />
        <button type="button" onClick={(event) => (event.currentTarget.textContent = 'Pressed')}>
          Press me
        </button>
        <Story />
      </>
    ),
  ],
  play: async ({ canvas, canvasElement, userEvent }) => {
    const body = within(canvasElement.ownerDocument.body)
    await waitFor(() => expect(canvas.getByRole('button', { name: /^Search/ })).toHaveTextContent('J'))
    await userEvent.click(canvas.getByRole('textbox', { name: 'Filter library' }))
    await userEvent.keyboard('jo')
    await expect(canvas.getByRole('textbox', { name: 'Filter library' })).toHaveValue('jo')
    canvas.getByRole('button', { name: 'Press me' }).focus()
    await userEvent.keyboard('{Enter}')
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Pressed' })).toBeVisible())
    await expect(body.queryByRole('combobox', { name: INPUT_NAME })).toBeNull()
  },
}

/** Keys pressed right after the last letter pick from the results for that text, even when those are not drawn yet. */
export const FastKeysPickFromTheNewResults: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^Search/ }))
    const body = within(canvasElement.ownerDocument.body)
    const input = await body.findByRole<HTMLInputElement>('combobox', { name: INPUT_NAME })
    await waitFor(() => expect(body.getAllByRole('option')).toHaveLength(ALL_ITEMS.length + 1))
    // All in one task, so that nothing can render in between.
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(input, 'moon')
    input.dispatchEvent(new InputEvent('input', { bubbles: true }))
    for (const key of ['ArrowDown', 'ArrowUp', 'ArrowUp']) input.dispatchEvent(new KeyboardEvent('keydown', { key, bubbles: true, cancelable: true }))
    await waitFor(() => expect(body.getAllByRole('option').at(-1)).toHaveTextContent('Search for “moon”'))
    await waitFor(() => expect(body.getAllByRole('option').at(-1)).toHaveAttribute('aria-selected', 'true'))
  },
}

/** Enter pressed for a text that is gone before its results came picks nothing. */
export const ChangedTextDropsEarlyKeys: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^Search/ }))
    const body = within(canvasElement.ownerDocument.body)
    const input = await body.findByRole<HTMLInputElement>('combobox', { name: INPUT_NAME })
    await waitFor(() => expect(body.getAllByRole('option')).toHaveLength(ALL_ITEMS.length + 1))
    const type = (text: string) => {
      Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(input, text)
      input.dispatchEvent(new InputEvent('input', { bubbles: true }))
    }
    type('moon')
    input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true }))
    type('moo')
    await waitFor(() => expect(body.getAllByRole('option').at(-1)).toHaveTextContent('Search for “moo”'))
    await expect(input).toBeVisible()
  },
}

/** Once there is text, a clear button empties the field and hands focus back to it. */
export const ClearsTheQuery: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^Search/ }))
    const body = within(canvasElement.ownerDocument.body)
    const input = await body.findByRole('combobox', { name: INPUT_NAME })
    await expect(body.queryByRole('button', { name: 'Clear search' })).toBeNull()
    await userEvent.type(input, 'moon')
    await userEvent.click(await body.findByRole('button', { name: 'Clear search' }))
    await waitFor(() => expect(input).toHaveValue(''))
    await waitFor(() => expect(input).toHaveFocus())
    await waitFor(() => expect(body.getAllByRole('option')).toHaveLength(ALL_ITEMS.length + 1))
  },
}
