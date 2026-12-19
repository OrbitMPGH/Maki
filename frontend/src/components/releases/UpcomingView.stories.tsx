import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, userEvent, waitFor } from 'storybook/test'
import { getFail, getHang, getJson } from '../../../.storybook/mocks/api'
import { bodyOf, phoneViewport, seeRole, seeText, textPlay, withWidth } from '../../../.storybook/storyHelpers'
import { UpcomingView } from './UpcomingView'

const meta = { component: UpcomingView, tags: ['ai-generated'] } satisfies Meta<typeof UpcomingView>
export default meta
type Story = StoryObj<typeof meta>

export const Timeline: Story = {
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.getAllByText('Lanterns Over Kasumi').length).toBeGreaterThan(0))
    await seeText(canvas, 'Running late', 'Further out')
    await waitFor(() => expect(canvas.getAllByLabelText(/^Likely /).length).toBeGreaterThan(0))
    await waitFor(() => expect(canvas.getAllByLabelText(/MANGA Plus has it scheduled for/).length).toBeGreaterThan(0))
  },
}
export const BarExplainsItsConfidence: Story = {
  play: async ({ canvas }) => {
    await userEvent.hover((await canvas.findAllByLabelText(/^Likely /))[0])
    await expect(await bodyOf().findByRole('tooltip')).toHaveTextContent(/came out inside their window/)
  },
}
export const LegendExplainsThePercentage: Story = { play: textPlay('How many recent chapters came out inside their window') }
export const NamesStayWhileDaysScroll: Story = {
  decorators: [withWidth(640)],
  play: async ({ canvasElement }) => {
    const pick = (root: ParentNode, sel: string) => waitFor(() => {
      const el = root.querySelector<HTMLElement>(sel)
      if (!el) throw new Error(`missing ${sel}`)
      return el
    })
    const panel = await pick(canvasElement, '.upcoming-panel')
    const name = await pick(panel, '.upcoming-row .upcoming-name-cell')
    const before = name.getBoundingClientRect().left
    panel.scrollLeft = 200
    await waitFor(() => expect(panel.scrollLeft).toBeGreaterThan(0))
    await waitFor(() => expect(Math.round(name.getBoundingClientRect().left)).toBe(Math.round(before)))
  },
}
export const Phone: Story = {
  ...phoneViewport,
  play: async ({ canvas }) => { await waitFor(() => expect(canvas.getAllByText('Lanterns Over Kasumi').length).toBeGreaterThan(0)) },
}
export const NothingToPlace: Story = { parameters: { msw: [getJson('/upcoming', [])] }, play: textPlay('No release estimates yet') }
export const Loading: Story = {
  parameters: { msw: [getHang('/upcoming')] },
  play: async ({ canvas, canvasElement }) => {
    await expect(await canvas.findByTestId('upcoming-skeleton')).toBeInTheDocument()
    await waitFor(() => expect(canvasElement.querySelectorAll('.upcoming-timeline .upcoming-row')).toHaveLength(5))
    await waitFor(() => expect(canvasElement.querySelectorAll('.upcoming-track .mantine-Skeleton-root')).toHaveLength(5))
  },
}
export const LoadFailed: Story = {
  parameters: { msw: [getFail('/upcoming')] },
  play: async ({ canvas }) => { await seeText(canvas, "Couldn't load upcoming releases"); await seeRole(canvas, 'button', 'Retry') },
}
