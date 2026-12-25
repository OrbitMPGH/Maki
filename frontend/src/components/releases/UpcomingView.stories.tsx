import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, userEvent, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failWith, neverResolve } from '../../../.storybook/mocks/api'
import { UpcomingView } from './UpcomingView'

const meta = {
  component: UpcomingView,
  tags: ['ai-generated'],
} satisfies Meta<typeof UpcomingView>

export default meta
type Story = StoryObj<typeof meta>

export const Timeline: Story = {
  play: async ({ canvas }) => {
    await waitFor(() => expect((canvas.getAllByText('Lanterns Over Kasumi')).length).toBeGreaterThan(0))
    await expect(await canvas.findByText('Running late')).toBeVisible()
    await expect(await canvas.findByText('Further out')).toBeVisible()
    await waitFor(() => expect(canvas.getAllByLabelText(/^Likely /).length).toBeGreaterThan(0))
    await waitFor(() => expect(canvas.getAllByLabelText(/MANGA Plus has it scheduled for/).length).toBeGreaterThan(0))
  },
}

export const BarExplainsItsConfidence: Story = {
  play: async ({ canvas }) => {
    const [bar] = await canvas.findAllByLabelText(/^Likely /)
    await userEvent.hover(bar)
    await expect(await within(document.body).findByRole('tooltip')).toHaveTextContent(/came out inside their window/)
  },
}

/** The percentage beside each name is explained in the legend. */
export const LegendExplainsThePercentage: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('How many recent chapters came out inside their window')).toBeVisible()
  },
}

/** The names stay in view while a narrow window scrolls the days sideways. */
export const NamesStayWhileDaysScroll: Story = {
  decorators: [
    (Story) => (
      <div style={{ width: 640 }}>
        <Story />
      </div>
    ),
  ],
  play: async ({ canvas, canvasElement }) => {
    // The loading skeleton has the same rows.
    await canvas.findAllByText('Lanterns Over Kasumi')
    const panel = await waitFor(() => {
      const el = canvasElement.querySelector<HTMLElement>('.upcoming-panel')
      if (!el) throw new Error('no timeline yet')
      return el
    })
    const name = await waitFor(() => {
      const el = panel.querySelector<HTMLElement>('.upcoming-row .upcoming-name-cell')
      if (!el) throw new Error('no rows yet')
      return el
    })
    const before = name.getBoundingClientRect().left
    panel.scrollLeft = 200
    await waitFor(() => expect(panel.scrollLeft).toBeGreaterThan(0))
    await waitFor(() => expect(Math.round(name.getBoundingClientRect().left)).toBe(Math.round(before)))
  },
}

export const Phone: Story = {
  parameters: { viewport: { defaultViewport: 'mobile1' } },
  globals: { viewport: { value: 'mobile1', isRotated: false } },
  play: async ({ canvas }) => {
    await waitFor(() => expect((canvas.getAllByText('Lanterns Over Kasumi')).length).toBeGreaterThan(0))
  },
}

export const NothingToPlace: Story = {
  parameters: { msw: [http.get(api('/upcoming'), () => HttpResponse.json([]))] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('No release estimates yet')).toBeVisible()
  },
}

export const Loading: Story = {
  parameters: { msw: [http.get(api('/upcoming'), neverResolve)] },
  play: async ({ canvas, canvasElement }) => {
    // The legend, then the timeline's rows with a name cell and a bar track.
    await expect(await canvas.findByTestId('upcoming-skeleton')).toBeInTheDocument()
    await waitFor(() => expect(canvasElement.querySelectorAll('.upcoming-timeline .upcoming-row')).toHaveLength(5))
    await waitFor(() => expect(canvasElement.querySelectorAll('.upcoming-track .mantine-Skeleton-root')).toHaveLength(5))
  },
}

export const LoadFailed: Story = {
  parameters: { msw: [http.get(api('/upcoming'), () => failWith(500))] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText("Couldn't load upcoming releases")).toBeVisible()
    await expect(await canvas.findByRole('button', { name: 'Retry' })).toBeVisible()
  },
}
