import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import '@mantine/charts/styles.css'
import { api, failWith, neverResolve } from '../../../../.storybook/mocks/api'
import { libraryFor, libraryGrowthHandler, libraryHandler, sectionProps } from '../../../../.storybook/mocks/insights'
import LibrarySection from './LibrarySection'

const meta = {
  component: LibrarySection,
  tags: ['ai-generated'],
  parameters: { layout: 'padded' },
  decorators: [
    (Story) => (
      <div className="stats-layout">
        <Story />
      </div>
    ),
  ],
  args: sectionProps,
} satisfies Meta<typeof LibrarySection>

export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Growth')).toBeVisible()
    await expect(await canvas.findByText('Composition')).toBeVisible()
    await expect(await canvas.findByText('Biggest on disk')).toBeVisible()
    await expect(await canvas.findByText('Genres in the library')).toBeVisible()
    await expect(await canvas.findByText(/delivered/)).toBeVisible()
  },
}

/** A reader sees only their own requests rather than everybody's. */
export const ReaderRequests: Story = {
  parameters: {
    msw: [
      http.get(api('/stats/library'), () =>
        HttpResponse.json({ ...libraryFor('rich'), requests: { allUsers: false, open: 1, resolved90d: 2, medianResolveHours: null } }),
      ),
    ],
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Your requests')).toBeVisible()
  },
}

export const EmptyLibrary: Story = {
  parameters: { msw: [libraryHandler('empty'), libraryGrowthHandler('empty')] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Nothing in the library yet.', { exact: false })).toBeVisible()
    await expect(await canvas.findByText('Disk used')).toBeVisible()
    await expect(canvas.queryByText('Growth')).toBeNull()
  },
}

/** Twelve months goes by month; the default 30 day window goes by day. */
export const TwelveMonths: Story = {
  args: {
    range: { from: '2025-10-20', to: '2026-10-19' },
    previous: { from: '2024-10-20', to: '2025-10-19' },
    preset: '12m',
    windowLabel: 'the last 12 months',
  },
}

export const Loading: Story = {
  parameters: { msw: [http.get(api('/stats/library'), () => neverResolve())] },
}

export const LoadFailed: Story = {
  parameters: { msw: [http.get(api('/stats/library'), () => failWith(500))] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText("Couldn't load library stats")).toBeVisible()
    await expect(await canvas.findByRole('button', { name: 'Retry' })).toBeVisible()
  },
}

export const GrowthFailed: Story = {
  parameters: { msw: [http.get(api('/stats/library/growth'), () => failWith(500))] },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText("Couldn't load library growth")).toBeVisible()
    await expect(canvas.queryByText('Nothing to show yet.')).toBeNull()
  },
}

/** A library with series but no status, type or rating data says so instead of three bare headings. */
export const CompositionWithoutData: Story = {
  parameters: {
    msw: [
      http.get(api('/stats/library'), () =>
        HttpResponse.json({ ...libraryFor('rich'), byStatus: [], byType: [], byContentRating: [] }),
      ),
    ],
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('No status, type or rating data yet.')).toBeVisible()
    await expect(canvas.queryByText('By status')).toBeNull()
  },
}

/** The request and monitor figures sit under their own heading, and a zero dims like any other. */
export const NoRequestsResolved: Story = {
  parameters: {
    msw: [
      http.get(api('/stats/library'), () =>
        HttpResponse.json({ ...libraryFor('rich'), requests: { allUsers: true, open: 0, resolved90d: 0, medianResolveHours: null } }),
      ),
    ],
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { name: 'Requests and monitoring' })).toBeVisible()
    const cell = (await canvas.findByText('All requests')).closest('.figure-strip-item')
    await expect(cell).toHaveAttribute('data-zero', 'true')
  },
}
