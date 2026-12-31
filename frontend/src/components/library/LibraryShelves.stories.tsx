import { useState } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { librarySeries, savedFilters } from '../../../.storybook/mocks/library'
import type { SavedFilterDto, SeriesDto } from '../../api/types'
import { DEFAULT_SPEC } from '../../lib/libraryFilter'
import { ALL, countSaved, SHELF_STATUSES, type Shelf } from '../../lib/libraryShelves'
import { LibraryShelves, type LibraryShelvesProps } from './LibraryShelves'
import { openShelfMenu } from './shelfRow'

/**
 * Three ways to a saved filter's menu: the button behind its name while it is open, a right click, long
 * press or the context menu key on any of them, and the "..." menu of the Library's toolbar.
 */
const meta = {
  component: LibraryShelves,
  parameters: { layout: 'padded' },
  args: {
    open: ALL,
    counts: {
      all: 1214,
      statuses: new Map([['PlanToRead', 640], ['Reading', 86], ['Completed', 402], ['OnHold', 51], ['Dropped', 35]]),
      saved: new Map([[1, 5], [2, 128], [3, 77]]),
      archived: 212,
    },
    statuses: SHELF_STATUSES,
    saved: savedFilters,
    changed: false,
    hasArchived: true,
    selecting: false,
    canSaveNew: true,
    onOpen: fn(),
    onSaveNew: fn(),
    onRename: fn(),
    onToggleDefault: fn(),
    onMove: fn(),
    onDelete: fn(),
    onSaveChanges: fn(),
    onRevert: fn(),
  },
  render: function Row(args: LibraryShelvesProps) {
    const [open, setOpen] = useState<Shelf>(args.open)
    return (
      <LibraryShelves
        {...args}
        open={open}
        onOpen={(to) => {
          args.onOpen(to)
          setOpen(to)
        }}
      />
    )
  },
} satisfies Meta<typeof LibraryShelves>

export default meta
type Story = StoryObj<typeof meta>

const shelfNames = (canvasElement: HTMLElement) =>
  [...canvasElement.querySelectorAll('[data-shelf]')].map((el) => el.getAttribute('data-shelf'))
const body = (canvasElement: HTMLElement) => within(canvasElement.ownerDocument.body)

export const Everything: Story = {
  play: async ({ args, canvas, canvasElement, userEvent }) => {
    await expect(canvas.getByRole('group', { name: 'Library view' })).toBeVisible()
    await expect(shelfNames(canvasElement)).toEqual([
      'all', ...SHELF_STATUSES.map((status) => `status:${status}`), 'saved:1', 'saved:2', 'saved:3', 'archived',
    ])
    const reading = canvas.getByRole('button', { name: /^Reading/ })
    await userEvent.click(reading)
    await expect(args.onOpen).toHaveBeenCalledWith({ kind: 'status', status: 'Reading' })
    await expect(reading).toHaveAttribute('aria-pressed', 'true')
    await expect(canvas.getByRole('button', { name: /^All/ })).toHaveAttribute('aria-pressed', 'false')
  },
}

/** Arrows, Home and End move the focus and open nothing. */
export const Keyboard: Story = {
  play: async ({ args, canvas, userEvent }) => {
    canvas.getByRole('button', { name: /^All/ }).focus()
    await userEvent.keyboard('{ArrowRight}{ArrowRight}')
    await expect(canvas.getByRole('button', { name: /^Plan to read/ })).toHaveFocus()
    await userEvent.keyboard('{End}')
    await expect(canvas.getByRole('button', { name: /^Archived/ })).toHaveFocus()
    await userEvent.keyboard('{ArrowRight}')
    await expect(canvas.getByRole('button', { name: /^All/ })).toHaveFocus()
    await expect(args.onOpen).not.toHaveBeenCalled()
    await userEvent.keyboard('{ArrowRight}{Enter}')
    await expect(args.onOpen).toHaveBeenCalledWith({ kind: 'status', status: 'Reading' })
  },
}

/** The open one has a button for its menu. */
export const MenuOfTheOpenFilter: Story = {
  args: { open: { kind: 'saved', id: 2 } },
  play: async ({ args, canvas, canvasElement, userEvent }) => {
    await expect(canvas.getAllByRole('button', { name: /^Options for/ })).toHaveLength(1)
    await userEvent.click(canvas.getByRole('button', { name: 'Options for Favourites' }))
    await expect(body(canvasElement).queryByRole('menuitem', { name: /^Save changes/ })).toBeNull()
    await userEvent.click(await body(canvasElement).findByRole('menuitem', { name: 'Move earlier' }))
    await expect(args.onMove).toHaveBeenCalledWith(savedFilters[1], -1)
  },
}

/** The others have the same menu behind a right click, and opening it opens no shelf. */
export const MenuOfAnotherFilter: Story = {
  play: async ({ args, canvas, canvasElement, userEvent }) => {
    const target = canvas.getByRole('button', { name: /^Favourites/ })
    const { left, top } = target.getBoundingClientRect()
    await userEvent.pointer({ keys: '[MouseRight]', target, coords: { clientX: left + 8, clientY: top + 8 } })
    const menu = await body(canvasElement).findByRole('menu', { name: 'Options for Favourites' })
    await userEvent.click(within(menu).getByRole('menuitem', { name: 'Rename' }))
    await expect(args.onRename).toHaveBeenCalledWith(savedFilters[1])
    await expect(args.onOpen).not.toHaveBeenCalled()
  },
}

/** What the toolbar's "..." menu does: focus on the shelf, its menu open, and back on it with Escape. */
export const MenuFromElsewhere: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    openShelfMenu(canvas.getByRole('group', { name: 'Library view' }), 3)
    await expect(await body(canvasElement).findByRole('menu', { name: 'Options for Finished, never rated' })).toBeVisible()
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(canvas.getByRole('button', { name: /^Finished, never rated/ })).toHaveFocus())
  },
}

export const ChangedSavedFilter: Story = {
  args: { open: { kind: 'saved', id: 1 }, changed: true },
  play: async ({ args, canvas, canvasElement, userEvent }) => {
    await expect(canvas.getByRole('button', { name: /^Ongoing and behind\s*Unsaved changes/ })).toBeVisible()
    const options = canvas.getByRole('button', { name: 'Options for Ongoing and behind' })
    await userEvent.click(options)
    await userEvent.click(await body(canvasElement).findByRole('menuitem', { name: 'Save changes to Ongoing and behind' }))
    await expect(args.onSaveChanges).toHaveBeenCalledWith(savedFilters[0])
    await userEvent.click(options)
    await userEvent.click(await body(canvasElement).findByRole('menuitem', { name: 'Go back to Ongoing and behind' }))
    await expect(args.onRevert).toHaveBeenCalledWith(savedFilters[0])
  },
}

export const NothingToSave: Story = {
  args: { canSaveNew: false },
  play: async ({ args, canvas, canvasElement, userEvent }) => {
    const add = canvas.getByRole('button', { name: 'Save these filters as a shelf' })
    await expect(add).toHaveAttribute('aria-disabled', 'true')
    await userEvent.hover(add)
    await expect(await body(canvasElement).findByText('Set a filter first')).toBeVisible()
    await userEvent.click(add)
    await expect(args.onSaveNew).not.toHaveBeenCalled()
  },
}

/** Archived has other actions, so a selection can't be taken there. The other shelves keep it. */
export const WhileSelecting: Story = {
  args: { selecting: true },
  play: async ({ args, canvas, canvasElement, userEvent }) => {
    const archived = canvas.getByRole('button', { name: /^Archived/ })
    await expect(archived).toHaveAttribute('aria-disabled', 'true')
    await userEvent.hover(archived)
    await expect(await body(canvasElement).findByText('Finish selecting first')).toBeVisible()
    await userEvent.click(archived)
    await expect(args.onOpen).not.toHaveBeenCalled()
    await userEvent.click(canvas.getByRole('button', { name: /^Completed/ }))
    await expect(args.onOpen).toHaveBeenCalledWith({ kind: 'status', status: 'Completed' })
  },
}

const ten: SavedFilterDto[] = [
  { statuses: ['Ongoing'], completeness: 'behind' },
  { tagIds: [1, 2] },
  { statuses: ['Completed'], ratingState: 'unrated' },
  { genres: ['Romance', 'Drama'], genreMatch: 'all' },
  { types: ['manhwa'], readMin: 1, readMax: 99 },
  { communityRatingMin: 8 },
  { sources: ['mangadex'], sourceState: 'hasDisabled' },
  { chapterMin: 100, chapterMode: 'total' },
  { yearMin: 2015, excludeGenres: ['Horror'] },
  { credits: ['Aoi Tanabe'], addedWithinDays: 90 },
].map((spec, i) => ({ id: i + 1, name: `Filter number ${i + 1}`, sortOrder: i, isDefault: i === 3, spec: { ...DEFAULT_SPEC, ...spec } }))

const manySeries: SeriesDto[] = Array.from({ length: 1200 }, (_, i) => ({ ...librarySeries[i % librarySeries.length], id: i + 1 }))

/** More than fits scrolls sideways, with the open one in view and Archived in its place at the end. */
export const TenSavedFilters: Story = {
  args: {
    saved: ten,
    open: { kind: 'saved', id: 10 },
    counts: { all: 1200, statuses: new Map([['Reading', 900], ['PlanToRead', 300]]), saved: new Map(ten.map((f) => [f.id, f.id * 31])), archived: 3 },
  },
  play: async ({ canvas, canvasElement }) => {
    const strip = canvasElement.querySelector<HTMLElement>('.library-shelves-scroll')!
    await expect(strip.scrollWidth).toBeGreaterThan(strip.clientWidth)
    const open = canvas.getByRole('button', { name: /^Filter number 10/ })
    await waitFor(() => expect(open.getBoundingClientRect().right).toBeLessThanOrEqual(strip.getBoundingClientRect().right))
    await expect(open.getBoundingClientRect().left).toBeGreaterThanOrEqual(strip.getBoundingClientRect().left)

    // What one count of a large library costs. The best of a few, as the browser does other things too.
    const opts = { allowedRatings: ['safe'], tagIds: undefined, sorts: ['added'], defaultDirs: {}, groups: ['none'] }
    const times = Array.from({ length: 5 }, () => {
      const start = performance.now()
      countSaved(manySeries, ten, opts, { readTracking: true, onDevice: null })
      return performance.now() - start
    })
    canvasElement.dataset.countMs = Math.min(...times).toFixed(2)
    await expect(Math.min(...times) / ten.length).toBeLessThan(10)
  },
}

export const LongNames: Story = {
  args: {
    open: { kind: 'saved', id: 2 },
    saved: savedFilters.map((f) => ({ ...f, isDefault: f.id === 2, name: `${f.name} but only the ones that I started before the summer holidays` })),
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const name = canvasElement.querySelector<HTMLElement>('[data-shelf="saved:1"] .library-shelf-name')!
    await expect(name.scrollWidth).toBeGreaterThan(name.clientWidth)
    await userEvent.hover(canvas.getByRole('button', { name: /^Ongoing and behind but only/ }))
    await waitFor(() => expect(canvasElement.ownerDocument.querySelector('.tip-body')).toHaveTextContent(/summer holidays$/))
  },
}

/** No series has a status, and nothing is saved or archived: no row for one shelf. */
export const OnlyAll: Story = {
  args: { statuses: [], saved: [], hasArchived: false },
  play: async ({ canvasElement }) => {
    await expect(canvasElement.querySelector('.library-shelves')).toBeNull()
  },
}

/** While the saved filters are counted, and for one with a search text: a name without a number. */
export const WithoutNumbers: Story = {
  args: { counts: null },
  play: async ({ canvasElement }) => {
    await expect(canvasElement.querySelector('.library-shelf-count')).toBeNull()
  },
}

export const Loading: Story = { args: { loading: true } }

export const Phone: Story = {
  args: { open: { kind: 'status', status: 'Completed' } },
  parameters: { viewport: { defaultViewport: 'mobile1' } },
  globals: { viewport: { value: 'mobile1', isRotated: false } },
  play: async ({ canvas, canvasElement }) => {
    // Archived scrolls with the others here.
    await expect(canvasElement.querySelector('.library-shelves-scroll [data-shelf="archived"]')).not.toBeNull()
    for (const shelf of canvas.getAllByRole('button', { pressed: false })) {
      await expect(shelf.getBoundingClientRect().height).toBeGreaterThanOrEqual(44)
    }
  },
}

/** Saved filters and Archived lie past the edge of a phone, so a button that stays leads to all of them. */
export const PhoneAllShelves: Story = {
  ...Phone,
  play: async ({ args, canvas, canvasElement, userEvent }) => {
    const all = canvas.getByRole('button', { name: 'All shelves' })
    await expect(all.getBoundingClientRect().right).toBeLessThanOrEqual(window.innerWidth)
    await userEvent.click(all)
    const sheet = within(await body(canvasElement).findByRole('menu'))
    await expect(sheet.getAllByRole('menuitemradio')).toHaveLength(shelfNames(canvasElement).length)
    await expect(sheet.getByRole('menuitemradio', { name: /^Completed/ })).toHaveAttribute('aria-checked', 'true')
    await userEvent.click(sheet.getByRole('menuitemradio', { name: /^Archived/ }))
    await expect(args.onOpen).toHaveBeenCalledWith({ kind: 'archived' })
  },
}

export const RightToLeft: Story = {
  args: { saved: ten, open: { kind: 'saved', id: 9 } },
  decorators: [
    (Story) => (
      <div dir="rtl">
        <Story />
      </div>
    ),
  ],
  play: async ({ canvas, canvasElement, userEvent }) => {
    const strip = canvasElement.querySelector<HTMLElement>('.library-shelves-scroll')!
    const open = canvas.getByRole('button', { name: /^Filter number 9/ })
    await waitFor(() => expect(open.getBoundingClientRect().left).toBeGreaterThanOrEqual(strip.getBoundingClientRect().left))
    open.focus()
    await userEvent.keyboard('{ArrowLeft}')
    await expect(canvas.getByRole('button', { name: /^Filter number 10/ })).toHaveFocus()
  },
}
