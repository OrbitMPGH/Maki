import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { statsPageBase } from '../../.storybook/mocks/insights'
import { clearTabState } from '../lib/pageState'
import StatsPage from './StatsPage'

const meta = {
  component: StatsPage,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen', router: { initialEntries: ['/stats'] }, msw: statsPageBase() },
  beforeEach: () => clearTabState(),
} satisfies Meta<typeof StatsPage>

export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { name: 'Stats' })).toBeVisible()
    await expect(await canvas.findByText('Day by day')).toBeVisible()
    await expect(await canvas.findByText('Hour of day and weekday')).toBeVisible()
    await expect(await canvas.findByText('Gone quiet', { selector: 'h4' })).toBeVisible()
    await expect(await canvas.findByText('Growth')).toBeVisible()
    await expect(await canvas.findByText('Level 12')).toBeVisible()
  },
}

/** An admin with other accounts on the instance can look at a reader's numbers; Rewind is only for your own. */
export const AdminReaderPicker: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const picker = await canvas.findByRole('combobox', { name: 'Reader' })
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Play Rewind' })).toBeEnabled())
    await userEvent.click(picker)
    await userEvent.click(await within(canvasElement.ownerDocument.body).findByRole('option', { name: 'Rin' }))
    await expect(canvas.queryByRole('button', { name: 'Play Rewind' })).toBeNull()
  },
}

export const Reader: Story = {
  parameters: { auth: 'reader', msw: statsPageBase() },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Day by day')).toBeVisible()
    await expect(canvas.queryByRole('combobox', { name: 'Reader' })).toBeNull()
  },
}

export const AllTime: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('radio', { name: 'All time' }))
    await waitFor(() => expect(canvas.getByRole('radio', { name: 'All time' })).toBeChecked())
    await expect(await canvas.findByText('Month by month')).toBeVisible()
  },
}

export const YearDrillDown: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('radio', { name: 'Year' }))
    await waitFor(() => expect(canvas.getByRole('combobox', { name: 'Year' })).toHaveValue('2026'))
    await waitFor(() => expect(canvas.getByRole('combobox', { name: 'Month' })).toHaveValue('Whole year'))
  },
}

/** A phone has the window, the year and whose numbers these are behind one button in the title's row. */
export const Phone: Story = {
  globals: { viewport: { value: 'mobile2', isRotated: false } },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const body = within(canvasElement.ownerDocument.body)
    const range = await canvas.findByRole('button', { name: /^Time range/ })
    await waitFor(() => expect(range).toHaveTextContent(/Maki.*30d/))
    await expect(canvas.queryByRole('radio', { name: '30 days' })).toBeNull()
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Rewind' })).toBeEnabled())

    await userEvent.click(range)
    await userEvent.click(await body.findByRole('menuitemradio', { name: 'Year' }))
    await userEvent.click(await body.findByRole('menuitemradio', { name: 'March' }))
    await waitFor(() => expect(range).toHaveTextContent('March 2026'))

    await userEvent.click(range)
    await userEvent.click(await body.findByRole('menuitemradio', { name: 'Rin' }))
    await waitFor(() => expect(range).toHaveTextContent('Rin'))
    await expect(canvas.queryByRole('button', { name: 'Rewind' })).toBeNull()
  },
}

export const DeepLinkedSection: Story = {
  parameters: { router: { initialEntries: ['/stats?section=progress'] }, msw: statsPageBase() },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('region', { name: 'Progress' })).toBeVisible()
  },
}
