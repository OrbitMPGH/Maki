import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { useLocation, useNavigate } from 'react-router-dom'
import { api, failWith, neverResolve } from '../../../.storybook/mocks/api'
import { looseFiles, seriesFilesPage, seriesMaps, seriesRow } from '../../../.storybook/mocks/operations/health'
import { AfterSignIn } from '../../../.storybook/AfterSignIn'
import { detailsClosed, expectPlace, fileDetails } from '../../../.storybook/fileDetails'
import { onPhone } from '../../../.storybook/phone'
import { expectPicked } from '../../../.storybook/selectionBar'
import { toastsSaying } from '../../../.storybook/mocks/toasts'
import HealthPage from './HealthPage'

const meta = {
  title: 'Pages/HealthPage/Files by series',
  component: HealthPage,
  tags: ['ai-generated'],
  decorators: [(Story) => <AfterSignIn><Story /></AfterSignIn>],
  parameters: { layout: 'fullscreen', router: { path: '/health', initialEntries: ['/health?tab=files'] } },
} satisfies Meta<typeof HealthPage>

export default meta
type Story = StoryObj<typeof meta>
type Canvas = Parameters<NonNullable<Story['play']>>[0]['canvas']
type Press = { click: (el: Element) => Promise<void> }

const page = (canvasElement: HTMLElement) => within(canvasElement.ownerDocument.body)
const kasumi = seriesMaps[0]
const sought = fn()

/** Opens the map of a series and hands back its squares. */
async function openMap(canvas: Canvas, userEvent: Press, title: string) {
  await userEvent.click(await canvas.findByRole('button', { name: `Show the files of ${title}` }))
  return within(await canvas.findByRole('group', { name: `Files of ${title}` }))
}

/** What the files need stands in the row: how many are broken and how, where they are, and one button for all of them. */
export const Rows: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await expect(await canvas.findByText('11 of 98 files')).toBeVisible()
    await expect(canvas.getByText('8 missing')).toBeVisible()
    await expect(canvas.getByRole('img', { name: '3 damaged. 8 missing, chapters 41 to 48' })).toBeVisible()
    await expect(canvas.getByText('28 files in 6 folders without a series')).toBeVisible()
    await expect(canvas.getByText('Copper Moth, Sugar Days, Overgrown and 3 more')).toBeVisible()
    // The folder of this one is offline, so nothing is offered.
    await expect(canvas.getByText('On hold')).toBeVisible()
    await userEvent.click(canvas.getByRole('button', { name: 'Download 11 again' }))
    await expect(await page(canvasElement).findByText('Requested 11 replacements')).toBeVisible()
  },
}

/** Files left out come back as one line for each reason, with the paths behind a button. */
export const SomeAreLeftOut: Story = {
  parameters: {
    msw: [
      http.post(api('/health/files/series/:id/repairs'), () =>
        HttpResponse.json({
          requested: 9,
          verifying: 0,
          failures: kasumi.files
            .slice(40, 42)
            .map(({ id, relativePath }) => ({ id, relativePath, message: 'A replacement for this file is already under way.' })),
        }),
      ),
    ],
  },
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Download 11 again' }))
    await expect(await canvas.findByText('Requested 9 replacements')).toBeVisible()
    await expect(canvas.getByText('2 files: A replacement for this file is already under way.')).toBeVisible()
    await expect(canvas.queryByText(/Ch\.41\.cbz$/)).toBeNull()
    await userEvent.click(canvas.getAllByRole('button', { name: 'Show files' })[0])
    await expect(await canvas.findByText(/Ch\.41\.cbz$/)).toBeVisible()
  },
}

const sourceless = seriesRow(seriesMaps[1])

/** No enabled source is linked to the series, so its button looks for one instead of asking for a download that can't come. */
export const NoSource: Story = {
  parameters: {
    msw: [
      http.get(api('/health/files/series'), () =>
        HttpResponse.json({ ...seriesFilesPage([]), total: 1, files: 1, items: [{ ...sourceless, actions: [{ kind: 'sources', count: 1 }] }] }),
      ),
      http.post(api('/sourcemapping/automatch'), async ({ request }) => {
        sought(await request.json())
        return HttpResponse.json({ queued: 1 })
      }),
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await expect(await canvas.findByText('No enabled source')).toBeVisible()
    await expect(canvas.queryByRole('button', { name: /^Download/ })).toBeNull()
    await userEvent.click(canvas.getByRole('button', { name: 'Find sources' }))
    await expect(await page(canvasElement).findByText('Looking for sources for 1 series')).toBeVisible()
    await expect(sought).toHaveBeenCalledWith({ seriesIds: [sourceless.id] })
  },
}

/** Every file of the first is missing, which the words say. The second has something to tell apart. */
export const StripOnlyWhereFilesDiffer: Story = {
  parameters: {
    msw: [
      http.get(api('/health/files/series'), () => {
        const [first, second] = [seriesMaps[1], seriesMaps[0]].map(seriesRow)
        return HttpResponse.json({
          ...seriesFilesPage([]),
          total: 2,
          files: 16,
          items: [{ ...first, files: 5, runs: [{ group: 'missing', count: 5, first: '1', last: '5' }], groups: [{ group: 'missing', count: 5 }] }, second],
        })
      }),
    ],
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('5 missing')).toBeVisible()
    const strips = canvas.getAllByRole('img', { name: /missing|damaged/ })
    await expect(strips).toHaveLength(1)
    await expect(strips[0].getBoundingClientRect().height).toBeLessThanOrEqual(6)
  },
}

function Address() {
  const { search } = useLocation()
  const navigate = useNavigate()
  return (
    <>
      <output data-testid="location" hidden>{search}</output>
      <button type="button" onClick={() => navigate(-1)}>Browser back</button>
      <button type="button" onClick={() => navigate('/health?tab=files&kind=missing')}>Missing files again</button>
    </>
  )
}

/** A link to one kind of problem lists that kind, in both views, until another one is chosen. Back brings it again. */
export const LinkToOneKind: Story = {
  decorators: [(Story) => <><Address /><Story /></>],
  parameters: { router: { path: '/health', initialEntries: ['/health?tab=files&kind=missing'] } },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const search = () => canvasElement.ownerDocument.querySelector('[data-testid="location"]')?.textContent
    await expect(await canvas.findByRole('button', { name: /^Finding.*Missing/ })).toBeVisible()
    await expect(canvas.getByRole('button', { name: /^State.*Open/ })).toBeVisible()
    await userEvent.click(canvas.getByRole('radio', { name: 'Files' }))
    await waitFor(() => expect(search()).toContain('view=files'))
    await expect(canvas.getByRole('button', { name: /^Finding.*Missing/ })).toBeVisible()
    await userEvent.click(canvas.getByRole('button', { name: /^Finding/ }))
    await userEvent.click(await page(canvasElement).findByRole('menuitemradio', { name: /^Duplicate/ }))
    await expect(await canvas.findByRole('button', { name: /^Finding.*Duplicate/ })).toBeVisible()
    await waitFor(() => expect(search()).toBe('?tab=files&view=files'))
    await userEvent.click(canvas.getByRole('button', { name: 'Browser back' }))
    await expect(await canvas.findByRole('button', { name: /^Finding.*Missing/ })).toBeVisible()
    await expect(search()).toBe('?tab=files&kind=missing')
  },
}

/** The kind goes with the tab: the Overview leads to all open files again, and the same link once more to all of its kind. */
export const LinkToOneKindAgain: Story = {
  decorators: [(Story) => <><Address /><Story /></>],
  parameters: { router: { path: '/health', initialEntries: ['/health?tab=files&kind=missing'] } },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const search = () => canvasElement.ownerDocument.querySelector('[data-testid="location"]')?.textContent
    const field = () => canvas.findByRole('textbox', { name: /^Search/ })
    await userEvent.type(await field(), 'moth')
    await waitFor(() => expect(search()).toBe('?tab=files'))
    await userEvent.click(canvas.getByRole('button', { name: 'Missing files again' }))
    await waitFor(async () => expect(await field()).toHaveValue(''))
    await expect(search()).toBe('?tab=files&kind=missing')
    await userEvent.click(canvas.getByRole('tab', { name: /^Overview/ }))
    await waitFor(() => expect(search()).toBe('?tab=overview'))
    await userEvent.click(await canvas.findByRole('button', { name: /^Files.*, Show files$/ }))
    await waitFor(() => expect(search()).toBe('?tab=files&state=open'))
    await expect(canvas.getByRole('tab', { name: /^Files/ })).toHaveAttribute('aria-selected', 'true')
    await expect(canvas.queryByRole('button', { name: /^Finding.*Missing/ })).toBeNull()
  },
}

/** Every file is a square. The arrow keys walk through them and Enter opens one, which the details then step on from. */
export const TheMap: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const map = await openMap(canvas, userEvent, 'Lanterns Over Kasumi')
    await expect(map.getAllByRole('button')).toHaveLength(98)
    const legend = await canvas.findByRole('list', { name: 'What the colors mean' })
    await expect(within(legend).getAllByRole('listitem').map((item) => item.textContent)).toEqual(['Fine', 'Missing', 'Damaged'])
    const first = map.getByRole('button', { name: 'Ch. 12, Corrupt' })
    await expect(first).toHaveAttribute('tabindex', '0')
    first.focus()
    await userEvent.keyboard('{ArrowRight}')
    await expect(map.getByRole('button', { name: 'Ch. 13, Fine' })).toHaveFocus()
    await userEvent.keyboard('{ArrowLeft}{Enter}')
    await expect(first).toHaveAttribute('aria-current', 'true')
    const details = await fileDetails(canvasElement)
    await expect(details.getByRole('heading', { name: 'Lanterns Over Kasumi' })).toBeVisible()
    await expectPlace(canvasElement, '1 of 56')
    await userEvent.click(details.getByRole('button', { name: 'Next file' }))
    await expectPlace(canvasElement, '2 of 56')
    await waitFor(() => expect(map.getByRole('button', { name: 'Ch. 41, Missing' })).toHaveAttribute('aria-current', 'true'))
  },
}

/** Above 300 files the fine ones that stand together are one square until it is pressed. */
export const LongSeries: Story = {
  play: async ({ canvas, userEvent }) => {
    const map = await openMap(canvas, userEvent, 'Ashen Crown Regression')
    await expect(map.getAllByRole('button')).toHaveLength(13)
    await userEvent.click(map.getByRole('button', { name: '1 to 119, 119 fine files. Show each of them.' }))
    await waitFor(() => expect(map.getByRole('button', { name: 'Ch. 1, Fine' })).toHaveFocus())
    await expect(map.getAllByRole('button')).toHaveLength(131)
  },
}

/** The box of a series picks its files, Space on a square picks one, and both are counted together. */
export const Picking: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('checkbox', { name: 'Select Lanterns Over Kasumi' }))
    await expectPicked(canvasElement, '1 series, 11 files')
    const map = await openMap(canvas, userEvent, 'Lanterns Over Kasumi')
    map.getByRole('button', { name: 'Ch. 12, Corrupt, selected' }).focus()
    await userEvent.keyboard(' ')
    await expectPicked(canvasElement, '1 series, 10 files')
    await detailsClosed(canvasElement)
    await expect(canvas.getByRole('checkbox', { name: 'Select Lanterns Over Kasumi' })).toBePartiallyChecked()
    await userEvent.click(canvas.getByRole('checkbox', { name: 'Select every series on this page' }))
    await expectPicked(canvasElement, '5 series, 56 files')
  },
}

/** Above the rows stand only the files found again elsewhere: each row has what is gone in its series, with a button. */
export const UnderMissing: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: /^Finding/ }))
    await userEvent.click(await page(canvasElement).findByRole('menuitemradio', { name: /^Missing/ }))
    await expect(await canvas.findByRole('button', { name: 'Relink it' })).toBeVisible()
    await expect(canvas.getByRole('button', { name: 'Download 11 again' })).toBeVisible()
    await expect(canvas.queryByText(/nowhere else in the library/)).toBeNull()
  },
}

/** Putting the last file of a series right goes on with the next series, and after the last one the details close. */
export const MovesOn: Story = {
  parameters: {
    msw: [http.get(api('/health/files/series'), () => HttpResponse.json(seriesFilesPage(seriesMaps.slice(0, 2))))],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const clear = async () => {
      const details = await fileDetails(canvasElement)
      await userEvent.click(await details.findByRole('button', { name: 'Clear the record' }))
      const confirm = await page(canvasElement).findByRole('dialog', { name: /^Clear the record for / })
      await userEvent.click(within(confirm).getByRole('button', { name: 'Clear the record' }))
    }
    const map = await openMap(canvas, userEvent, 'Lanterns Over Kasumi')
    await userEvent.click(map.getByRole('button', { name: 'Ch. 48, Missing' }))
    await clear()
    await expect((await page(canvasElement).findAllByText('Cleared the record'))[0]).toBeVisible()
    await expectPlace(canvasElement, '10 of 12')
    const details = await fileDetails(canvasElement)
    await userEvent.click(details.getByRole('button', { name: 'Next file' }))
    await expectPlace(canvasElement, '11 of 12')
    await userEvent.click(details.getByRole('button', { name: 'Next file' }))
    await expectPlace(canvasElement, '12 of 12')
    await expect(await canvas.findByRole('group', { name: 'Files of The Ninth Kitchen' })).toBeVisible()
    await clear()
    await detailsClosed(canvasElement)
  },
}

/** The button of a series with files that are there twice opens the first pair. */
export const CompareOpensTheFirst: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Compare 8' }))
    const details = await fileDetails(canvasElement)
    await expect(details.getByText('2 identical copies')).toBeVisible()
    await expect(details.getAllByText('Ch. 120')[0]).toBeVisible()
  },
}

const reviewed = fn()

/** Files somebody has answered leave the list, and Undo asks about them again. */
export const IgnoreAndUndo: Story = {
  parameters: {
    msw: [
      http.post(api('/health/findings/review'), async ({ request }) => {
        reviewed(((await request.json()) as { state: string }).state)
        return HttpResponse.json({ updated: 1, stale: 0 })
      }),
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    reviewed.mockClear()
    await userEvent.click(await canvas.findByRole('button', { name: 'More actions for The Ninth Kitchen' }))
    await userEvent.click(await page(canvasElement).findByRole('menuitem', { name: 'Ignore' }))
    await expect(await page(canvasElement).findByText('Ignored 1 file')).toBeVisible()
    await userEvent.click(page(canvasElement).getByRole('button', { name: /^Undo/ }))
    await waitFor(() => expect(reviewed.mock.calls).toEqual([['ignored'], ['open']]))
  },
}

export const IgnoreFails: Story = {
  parameters: { msw: [http.post(api('/health/findings/review'), () => failWith(500, 'The database is locked'))] },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'More actions for The Ninth Kitchen' }))
    await userEvent.click(await page(canvasElement).findByRole('menuitem', { name: 'Ignore' }))
    await waitFor(() => expect(toastsSaying('The database is locked')).toHaveLength(1))
  },
}

/** The files of no series have their own row, which leads to them one by one. */
export const LooseFiles: Story = {
  parameters: {
    msw: [http.get(api('/health/files/series'), () => HttpResponse.json(seriesFilesPage([], { loose: looseFiles })))],
  },
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Show files' }))
    await expect(await canvas.findByRole('checkbox', { name: 'Select every file on this page' })).toBeVisible()
    await expect(canvas.getByRole('button', { name: /^Finding.*Not linked/ })).toBeVisible()
    await userEvent.click(canvas.getByRole('radio', { name: 'Series' }))
    await expect(await canvas.findByText('28 files in 6 folders without a series')).toBeVisible()
  },
}

export const OnAPhone: Story = {
  globals: onPhone().globals,
  parameters: { ...onPhone().parameters },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const map = await openMap(canvas, userEvent, 'Lanterns Over Kasumi')
    const square = map.getByRole('button', { name: 'Ch. 41, Missing' })
    await expect(square.getBoundingClientRect().height).toBeGreaterThanOrEqual(44)
    await userEvent.click(square)
    await expect((await fileDetails(canvasElement)).getByText('File is gone from disk')).toBeVisible()
  },
}

export const Loading: Story = {
  parameters: { msw: [http.get(api('/health/files/series'), () => neverResolve())] },
}

export const LoadFailed: Story = {
  parameters: { msw: [http.get(api('/health/files/series'), () => failWith(500, 'The inventory could not be read'))] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('The inventory could not be read')).toBeVisible()
    await expect(canvas.getByRole('button', { name: 'Retry' })).toBeVisible()
  },
}

export const Empty: Story = {
  parameters: { msw: [http.get(api('/health/files/series'), () => HttpResponse.json(seriesFilesPage([])))] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('No open file problems')).toBeVisible()
  },
}
