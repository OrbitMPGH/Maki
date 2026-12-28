import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failWith, neverResolve } from '../../.storybook/mocks/api'
import { chaptersFor, filesFor, seriesMsw } from '../../.storybook/mocks/series'
import { monoText } from '../../.storybook/monoText'
import { expectPicked, pressInBar, selectionBar } from '../../.storybook/selectionBar'
import { SeriesFilesSection } from './SeriesFilesSection'

const meta = {
  component: SeriesFilesSection,
  tags: ['ai-generated'],
  args: { seriesId: 1 },
  parameters: { layout: 'padded', msw: seriesMsw() },
} satisfies Meta<typeof SeriesFilesSection>

export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await expect(await canvas.findByText(monoText(/Bonus booklet/))).toBeVisible()
    // An unlinked file offers Link chapters once, under Mapped to, with no second link icon.
    const link = canvas.getAllByRole('button', { name: 'Link chapters' })
    await expect(link).toHaveLength(2)
    // What the file name says shows on hover, only where the file is not mapped to that.
    await userEvent.hover(link[1])
    await waitFor(() => expect(within(canvasElement.ownerDocument.body).getByText('The file name says Vol. 3.')).toBeVisible())
    await expect(canvas.queryByRole('button', { name: /Change linked chapters of Bonus booklet/ })).toBeNull()
    await expect(canvas.getAllByRole('button', { name: /^Change linked chapters of / }).length).toBeGreaterThan(0)
  },
}

/** The missing-files banner says what needs attention, so the count line above it stays away. */
export const MostlyMissing: Story = {
  parameters: {
    msw: seriesMsw(
      http.get(api('/series/:id/files'), () =>
        HttpResponse.json(filesFor(1, chaptersFor(1)).map((f) => ({ ...f, onDisk: false, status: 'missing' }))),
      ),
    ),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/files listed for this series are missing from disk/)).toBeVisible()
    await expect(canvas.queryByText(/need attention/)).toBeNull()
  },
}

export const SelectAndDelete: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    // Select takes its place from the tab's count and unlocks once the listing lands.
    const select = await canvas.findByRole('button', { name: 'Select' })
    await waitFor(() => expect(select).toBeEnabled())
    await userEvent.click(select)
    await userEvent.click(await within(await selectionBar(canvasElement)).findByRole('button', { name: /^All \d+ on disk$/ }))
    await pressInBar(canvasElement, userEvent, 'Delete')
    const dialog = await within(canvasElement.ownerDocument.body).findByRole('dialog')
    await expect(await within(dialog).findByRole('button', { name: 'Delete files' })).toBeVisible()
    await expect(within(dialog).getByText(/^\d+ files, [\d.]+ (GB|MB)$/)).toBeVisible()
    await expect(await within(dialog).findByText('They go to the recycle bin for 14 days.')).toBeVisible()
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Cancel' }))
  },
}

/** A row's own Delete is about that one file: nothing is being selected, so no bar comes with it. */
export const DeleteOneBringsNoBar: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const page = within(canvasElement.ownerDocument.body)
    await userEvent.click((await canvas.findAllByRole('button', { name: /^More actions for / }))[0])
    await userEvent.click(await page.findByRole('menuitem', { name: 'Delete file' }))
    const dialog = await page.findByRole('dialog', { name: 'Delete files?' })
    await expect(within(dialog).getByText(/^1 file/)).toBeVisible()
    await expect(page.queryByRole('toolbar', { name: 'Selected files' })).toBeNull()
  },
}

const onDeleteFiles = fn()

/** What the server couldn't delete stays picked, and the next try is about that alone. */
export const RefusedFilesStayPicked: Story = {
  parameters: {
    msw: (() => {
      let files = filesFor(1, chaptersFor(1))
      return seriesMsw(
        http.get(api('/series/:id/files'), () => HttpResponse.json(files)),
        http.delete(api('/series/:id/files'), async ({ request }) => {
          const relativePaths = (await request.json()) as string[]
          onDeleteFiles(relativePaths)
          files = files.filter((f) => !relativePaths.slice(1).includes(f.relativePath))
          return HttpResponse.json({ deleted: relativePaths.length - 1, failed: 1 })
        }),
      )
    })(),
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    onDeleteFiles.mockClear()
    const select = await canvas.findByRole('button', { name: 'Select' })
    await waitFor(() => expect(select).toBeEnabled())
    await userEvent.click(select)
    const boxes = (await canvas.findAllByRole('checkbox', { name: /^Select / })).filter((box) => !(box as HTMLInputElement).disabled)
    for (const box of boxes.slice(0, 3)) await userEvent.click(box)
    await expectPicked(canvasElement, '3 selected')
    await pressInBar(canvasElement, userEvent, 'Delete')
    const dialog = await within(canvasElement.ownerDocument.body).findByRole('dialog', { name: 'Delete files?' })
    await userEvent.click(within(dialog).getByRole('button', { name: 'Delete files' }))
    await expectPicked(canvasElement, '1 selected')
    await expect(onDeleteFiles).toHaveBeenCalledTimes(1)
    await expect(boxes[0]).toBeChecked()
  },
}

export const BinRefusesDelete: Story = {
  parameters: {
    msw: seriesMsw(
      http.delete(api('/series/:id/files'), () =>
        HttpResponse.json({ code: 'error.recycleBin.unavailable', error: 'No recycle bin', permanentDeleteAvailable: true }, { status: 409 }),
      ),
    ),
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    // Select takes its place from the tab's count and unlocks once the listing lands.
    const select = await canvas.findByRole('button', { name: 'Select' })
    await waitFor(() => expect(select).toBeEnabled())
    await userEvent.click(select)
    await userEvent.click(await within(await selectionBar(canvasElement)).findByRole('button', { name: /^All \d+ on disk$/ }))
    await pressInBar(canvasElement, userEvent, 'Delete')
    const dialog = await within(canvasElement.ownerDocument.body).findByRole('dialog')
    await userEvent.click(await within(dialog).findByRole('button', { name: 'Delete files' }))
    await expect(await within(dialog).findByRole('button', { name: 'Delete permanently' })).toBeVisible()
    await expect(within(dialog).getByText('They are deleted for good.')).toBeVisible()
  },
}

export const AllLinked: Story = {
  parameters: {
    msw: seriesMsw(
      http.get(api('/series/:id/files'), () => HttpResponse.json(filesFor(1, chaptersFor(1)).filter((f) => f.status === 'linked'))),
    ),
  },
  // The column has room for every name, so none loses its middle: a short tail ("1.cbz") once
  // cost its row the end of the series name while the longer "10.cbz" rows showed in full.
  play: async ({ canvasElement, canvas }) => {
    await canvas.findAllByText('Ch. 12')
    const heads = [...canvasElement.querySelectorAll<HTMLElement>('.files-cell-name .mono-value-head')]
    await expect(heads.length).toBeGreaterThan(9)
    for (const head of heads) await expect(head.scrollWidth).toBeLessThanOrEqual(head.clientWidth)
  },
}

/** Japanese names: a wide character takes about two columns, so the reserved end of the name still
 *  fits its whole tail. */
export const JapaneseNames: Story = {
  parameters: {
    msw: seriesMsw(
      http.get(api('/series/:id/files'), () =>
        HttpResponse.json(
          filesFor(1, chaptersFor(1))
            .filter((f) => f.status === 'linked')
            .map((f, i) => ({ ...f, fileName: `よふかしのうた 第${i + 1}話.cbz`, relativePath: `よふかしのうた 第${i + 1}話.cbz` })),
        ),
      ),
    ),
  },
  play: async ({ canvasElement, canvas }) => {
    await canvas.findAllByText('Ch. 12')
    const tails = [...canvasElement.querySelectorAll<HTMLElement>('.files-cell-name .mono-value-tail')]
    await expect(tails.length).toBeGreaterThan(9)
    for (const tail of tails) await expect(tail.scrollWidth).toBeLessThanOrEqual(tail.clientWidth)
  },
}

/** A volume's chapters collapse into runs, so a long list never ends in a cut-off number. */
export const VolumeChapterRuns: Story = {
  parameters: {
    msw: seriesMsw(
      http.get(api('/series/:id/files'), () =>
        HttpResponse.json(
          filesFor(1, chaptersFor(1))
            .filter((f) => f.isVolume)
            .map((f) => ({ ...f, status: 'linked', mappedChapters: ['1', '2', '3', '4', '4.5', '6'] })),
        ),
      ),
    ),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Ch. 1–4, 4.5, 6')).toBeVisible()
  },
}

export const Empty: Story = {
  parameters: { msw: seriesMsw(http.get(api('/series/:id/files'), () => HttpResponse.json([]))) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('No files in the series folder.')).toBeVisible()
  },
}

export const Scanning: Story = {
  parameters: { msw: seriesMsw(http.get(api('/series/:id/files'), () => neverResolve())) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(/Scanning folder/)).toBeVisible()
  },
}

export const Reader: Story = {
  parameters: { auth: 'reader', msw: seriesMsw() },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(monoText(/Bonus booklet/))).toBeVisible()
    await expect(canvas.queryByRole('button', { name: 'Relink files' })).toBeNull()
  },
}

export const FolderNotFound: Story = {
  parameters: { msw: seriesMsw(http.get(api('/series/:id/files'), () => failWith(404, 'Series folder not found'))) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText("Couldn't load the series folder")).toBeVisible()
    await expect(canvas.getByText('Series folder not found')).toBeVisible()
    await expect(canvas.queryByText('No files in the series folder.')).toBeNull()
  },
}

/** Offline with no saved copy of the listing: the folder is not empty, this device just cannot see it. */
export const Offline: Story = {
  parameters: {
    msw: seriesMsw(
      http.get(api('/series/:id/files'), () =>
        HttpResponse.json({ code: 'offline.unavailable', error: 'Not available offline' }, { status: 503 }),
      ),
    ),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Not available offline')).toBeVisible()
    await expect(canvas.queryByText('No files in the series folder.')).toBeNull()
  },
}

export const ReaderCannotDelete: Story = {
  parameters: { auth: 'reader' },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText(monoText(/Bonus booklet/))).toBeVisible()
    await expect(canvas.queryByRole('button', { name: 'Select' })).toBeNull()
    await expect(canvas.queryByRole('button', { name: /^More actions for / })).toBeNull()
  },
}
