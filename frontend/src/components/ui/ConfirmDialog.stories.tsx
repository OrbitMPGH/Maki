import { useState, type ComponentProps } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { TextInput } from '@mantine/core'
import { expect, fn, waitFor, within } from 'storybook/test'
import { IconEye, IconFileZip, IconLinkOff } from '../../lib/icons'
import { SourceIcon } from '../../sourceIcons'
import { ConfirmDialog, type ConfirmItem } from './ConfirmDialog'
import { Thumb } from './Thumb'
import { Modal } from './Modal'

const meta = {
  component: ConfirmDialog,
  tags: ['ai-generated'],
  args: {
    opened: true,
    onClose: fn(),
    onConfirm: fn(),
    title: 'Delete Favourites?',
    children: "It comes off 14 series, which stay in your library. This can't be undone.",
    confirmLabel: 'Delete tag',
  },
} satisfies Meta<typeof ConfirmDialog>

export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ args, canvasElement, userEvent }) => {
    // Mantine renders the modal in a portal on document.body, outside the story canvas.
    const body = within(canvasElement.ownerDocument.body)
    const dialog = await body.findByRole('dialog', { name: 'Delete Favourites?' })
    await waitFor(() => expect(dialog).toBeVisible())
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Cancel' }))
    await waitFor(() => expect(args.onClose).toHaveBeenCalled())
    await expect(args.onConfirm).not.toHaveBeenCalled()
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Delete tag' }))
    await expect(args.onConfirm).toHaveBeenCalledOnce()
  },
}

export const Loading: Story = {
  args: { loading: true },
}

export const DescriptionOnly: Story = {
  args: {
    title: 'Rename every series',
    description: 'Renames the folders and files of all 124 series on disk to match the formats above. This can take a while.',
    children: undefined,
    confirmLabel: 'Rename all',
  },
}

export const WithDetails: Story = {
  args: {
    description: 'It comes off 14 series, which stay in your library.',
    children: (
      <ul style={{ margin: 0, paddingLeft: 18 }}>
        <li>The Salt Cartographer</li>
        <li>Crown of Ash and Rain</li>
        <li>Glass Harbor Nocturne</li>
      </ul>
    ),
    status: '14 series affected',
  },
}

/** A second look at something that removes nothing: the accent tile and button instead of red. */
export const DefaultTone: Story = {
  args: {
    tone: 'default',
    icon: IconEye,
    title: 'Mark chapters 1 to 24 watched?',
    children: "Watched chapters don't count toward your reading stats.",
    confirmLabel: 'Mark 24 chapters watched',
  },
  play: async ({ canvasElement }) => {
    const body = within(canvasElement.ownerDocument.body)
    const dialog = await body.findByRole('dialog', { name: 'Mark chapters 1 to 24 watched?' })
    await expect(dialog.querySelector('.confirm-tile')).toHaveAttribute('data-tone', 'default')
  },
}

/** Escape in another dialog opened over the confirm (the command palette, say) closes that one, not the confirm. */
function WithDialogAbove(args: ComponentProps<typeof ConfirmDialog>) {
  const [above, setAbove] = useState(true)
  return (
    <>
      <ConfirmDialog {...args} />
      <Modal opened={above} onClose={() => setAbove(false)} title="Search" zIndex={1100}>
        <TextInput aria-label="Search" data-autofocus />
      </Modal>
    </>
  )
}

export const EscapeInDialogAbove: Story = {
  render: (args) => <WithDialogAbove {...args} />,
  play: async ({ args, canvasElement, userEvent }) => {
    const body = within(canvasElement.ownerDocument.body)
    const search = await body.findByRole('textbox', { name: 'Search' })
    search.focus()
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(body.queryByRole('textbox', { name: 'Search' })).toBeNull())
    await expect(args.onClose).not.toHaveBeenCalled()
    await expect(body.getByRole('dialog', { name: 'Delete Favourites?' })).toBeVisible()
  },
}

type Files = 'keep' | 'delete'
type Counts = { chapters: number; files: number } | 'counting' | undefined

/** What the series page will pass for a source, from `useSourceMappingRemoval`. */
function removeSourceItems(counts: Counts, files: Files, onFiles: (value: Files) => void): ConfirmItem[] {
  const count = (of: 'chapters' | 'files') => (typeof counts === 'object' ? counts[of] : counts)
  return [
    {
      effect: 'goes',
      count: count('chapters'),
      label: (n) => (n === undefined ? 'Chapters only MangaDex lists' : `${n} chapters only MangaDex lists`),
      note: "Their reading progress and bookmarks go too. This can't be undone.",
    },
    { effect: 'stays', label: 'Chapters another source lists', note: 'They stay and switch over.' },
    {
      effect: 'choice',
      icon: IconFileZip,
      count: count('files'),
      label: (n) => (n === undefined ? 'Files become unlinked' : `${n} files become unlinked`),
      note: files === 'keep' ? 'They stay in the Files tab.' : 'They are deleted for good.',
      choice: { value: files, onChange: onFiles },
    },
    { effect: 'note', icon: IconLinkOff, label: "Maki won't link it again on its own", note: 'Linking it by hand undoes that.' },
  ]
}

function RemoveSource({ counts, ...args }: ComponentProps<typeof ConfirmDialog> & { counts: Counts }) {
  const [files, setFiles] = useState<Files>('keep')
  return <ConfirmDialog {...args} items={removeSourceItems(counts, files, setFiles)} />
}

const unlink = fn()
const removeSource = {
  title: 'Remove MangaDex?',
  children: undefined,
  media: <SourceIcon name="mangadex" size={40} />,
  context: 'From Glass Harbor Nocturne, 2 other sources stay',
  confirmLabel: 'Remove source',
  alternative: { label: 'Only unlink', note: 'Chapters and files stay as they are.', onClick: unlink },
} satisfies Partial<ComponentProps<typeof ConfirmDialog>>

/** Several consequences: one line each, the worst first, and the files as a choice in their own line. */
export const RemoveSourceWithCounts: Story = {
  args: removeSource,
  render: (args) => <RemoveSource {...args} counts={{ chapters: 12, files: 8 }} />,
  play: async ({ args, canvasElement, userEvent }) => {
    unlink.mockClear()
    const body = within(canvasElement.ownerDocument.body)
    const dialog = await body.findByRole('dialog', { name: 'Remove MangaDex?' })
    // Focus starts on the close button, as in every other confirm, and Tab reaches the rest in order.
    await waitFor(() => expect(dialog.querySelector('.utility-modal-close')).toHaveFocus())
    const items = await within(dialog).findAllByRole('listitem')
    await expect(items.map((i) => i.getAttribute('data-effect'))).toEqual(['goes', 'stays', 'choice', 'note'])
    await userEvent.tab()
    await expect(await within(dialog).findByRole('radio', { name: 'Keep' })).toHaveFocus()
    await userEvent.keyboard('{ArrowRight}')
    await waitFor(() => expect(items[2]).toHaveAttribute('data-effect', 'goes'))
    await expect(items[2]).toHaveTextContent('8 files become unlinked')
    await userEvent.tab()
    await userEvent.keyboard('{Enter}')
    await waitFor(() => expect(unlink).toHaveBeenCalledOnce())
    await expect(args.onConfirm).not.toHaveBeenCalled()
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(args.onClose).toHaveBeenCalledOnce())
  },
}

export const RemoveSourceCounting: Story = {
  args: removeSource,
  render: (args) => <RemoveSource {...args} counts="counting" />,
}

/** The numbers could not be had: the lines say the same without them. */
export const RemoveSourceWithoutCounts: Story = {
  args: removeSource,
  render: (args) => <RemoveSource {...args} counts={undefined} />,
}

function CountsArrive(args: ComponentProps<typeof ConfirmDialog>) {
  const [counts, setCounts] = useState<Counts>('counting')
  return (
    <RemoveSource
      {...args}
      counts={counts}
      status={<button onClick={() => setCounts({ chapters: 12, files: 8 })}>Counts arrive</button>}
    />
  )
}

/** Nothing moves when the numbers come in. Also the footer with both a status and the gentler way out. */
export const CountsArriveInPlace: Story = {
  args: removeSource,
  render: (args) => <CountsArrive {...args} />,
  play: async ({ canvasElement, userEvent }) => {
    const body = within(canvasElement.ownerDocument.body)
    const dialog = await body.findByRole('dialog', { name: 'Remove MangaDex?' })
    const items = await within(dialog).findAllByRole('listitem')
    const tops = () => items.map((i) => Math.round(i.getBoundingClientRect().top))
    const before = tops()
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Counts arrive' }))
    await waitFor(() => expect(items[0]).toHaveTextContent('12 chapters only MangaDex lists'))
    await expect(items[0]).not.toHaveAttribute('aria-busy')
    await expect(tops()).toEqual(before)
  },
}

function RemoveSeries({ start = 'keep', ...args }: ComponentProps<typeof ConfirmDialog> & { start?: Files }) {
  const [files, setFiles] = useState<Files>(start)
  return (
    <ConfirmDialog
      {...args}
      items={[
        { effect: 'goes', label: 'The series and its 162 chapters', note: "Removing a series from Maki can't be undone." },
        { effect: 'stays', label: 'Your reading history in Stats' },
        {
          effect: 'choice',
          icon: IconFileZip,
          label: '159 files, 4.2 GB',
          note: files === 'keep' ? 'They stay on disk.' : 'They go to the recycle bin for 30 days.',
          choice: { value: files, onChange: setFiles },
        },
      ]}
    />
  )
}

const removeSeries = {
  title: 'Remove Lanterns Over Kasumi?',
  children: undefined,
  media: <Thumb src="/api/v1/mediacover/1/cover.jpg" width={40} />,
  confirmLabel: 'Remove series',
} satisfies Partial<ComponentProps<typeof ConfirmDialog>>

export const RemoveSeriesKeepFiles: Story = {
  args: removeSeries,
  render: (args) => <RemoveSeries {...args} />,
}

export const RemoveSeriesDeleteFiles: Story = {
  args: removeSeries,
  render: (args) => <RemoveSeries {...args} start="delete" />,
}

const longItems: ConfirmItem[] = [
  {
    effect: 'goes',
    label: "1,284 chapters only A Mirror Of A Mirror Of The Old Scanlation Archive (Community Edition) lists",
    note: "Their reading progress and bookmarks go too, for every reader on this server who has opened any of them. This can't be undone.",
  },
  { effect: 'stays', label: '/manga/library/one-very-long-folder-name-without-any-spaces-in-it/volume-01.cbz' },
  { effect: 'choice', label: 'Every file that came from this source and is not shared with another chapter', choice: { value: 'keep', onChange: () => {} } },
]

export const VeryLongLines: Story = {
  args: {
    ...removeSource,
    title: 'Remove A Mirror Of A Mirror Of The Old Scanlation Archive (Community Edition)?',
    context: 'From The Reincarnated Lighthouse Keeper Only Wants a Quiet Life by the Sea, 2 other sources stay',
    items: longItems,
  },
}

const germanItems: ConfirmItem[] = [
  {
    effect: 'goes',
    label: '12 Kapitel, die nur MangaDex führt',
    note: 'Lesefortschritt und Lesezeichen dazu gehen mit. Das lässt sich nicht rückgängig machen.',
  },
  { effect: 'stays', label: 'Kapitel, die eine andere Quelle führt', note: 'Sie bleiben und wechseln die Quelle.' },
  {
    effect: 'choice',
    icon: IconFileZip,
    label: '8 Dateien verlieren ihre Verknüpfung',
    note: 'Sie bleiben im Reiter Dateien.',
    choice: { value: 'keep', onChange: () => {} },
  },
]

export const German: Story = {
  args: {
    ...removeSource,
    title: 'MangaDex entfernen?',
    context: 'Aus Glass Harbor Nocturne, 2 weitere Quellen bleiben',
    items: germanItems,
    confirmLabel: 'Quelle entfernen',
    alternative: { label: 'Nur Verknüpfung lösen', onClick: unlink },
  },
  globals: { locale: 'de' },
}

export const Phone: Story = {
  ...RemoveSourceWithCounts,
  play: undefined,
  parameters: { viewport: { defaultViewport: 'mobile1' } },
  globals: { viewport: { value: 'mobile1', isRotated: false } },
}

/** The longest words at the narrowest width: the alternative on its own line, the red button lower right, nothing cut. */
export const GermanPhone: Story = {
  args: { ...German.args, confirmLabel: 'Quelle und Verknüpfungen entfernen' },
  globals: { locale: 'de', viewport: { value: 'mobile1', isRotated: false } },
  play: async ({ canvasElement }) => {
    const body = within(canvasElement.ownerDocument.body)
    const dialog = await body.findByRole('dialog', { name: 'MangaDex entfernen?' })
    await waitFor(() => expect(Math.round(dialog.getBoundingClientRect().bottom)).toBe(window.innerHeight))
    const buttons = [...dialog.querySelectorAll<HTMLElement>('.modal-footer button')]
    await expect(buttons).toHaveLength(3)
    for (const button of buttons) {
      await expect(button.getBoundingClientRect().height).toBeGreaterThanOrEqual(48)
      await expect(button.scrollWidth).toBeLessThanOrEqual(button.clientWidth)
    }
  },
}
