import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api, failWith, neverResolve } from '../../../.storybook/mocks/api'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { SplitPreview } from './SplitPreview'

const meta = {
  component: SplitPreview,
  tags: ['ai-generated'],
  parameters: { msw: settingsMsw() },
  args: { height: 5000 },
} satisfies Meta<typeof SplitPreview>

export default meta
type Story = StoryObj<typeof meta>

export const CutsInTheGutters: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Tower of the Long Night')).toBeVisible()
    await expect(canvas.getByText(/Ch\.41, page 4, 15,?200 px tall/)).toBeVisible()
    await expect(await canvas.findByText('Becomes 4 pages. Each dashed line is a cut.')).toBeVisible()
    await waitFor(() => expect(canvas.getAllByTestId('split-cut')).toHaveLength(3))
    await expect(await canvas.findByRole('img', { name: 'Tallest page' })).toBeInTheDocument()
  },
}

/** The strip is taller than its view, so a line under it counts the cuts still out of sight. */
export const CutsBelowTheFold: Story = {
  play: async ({ canvas }) => {
    const strip = await canvas.findByRole('group', { name: 'Tallest page with its cuts' })
    await expect(await canvas.findByText('3 more cuts below')).toBeVisible()

    strip.scrollTop = 1000
    strip.dispatchEvent(new Event('scroll'))
    await expect(await canvas.findByText('2 more cuts below')).toBeVisible()

    strip.scrollTop = strip.scrollHeight
    strip.dispatchEvent(new Event('scroll'))
    await waitFor(() => expect(canvas.getByText(/more cuts? below/)).not.toBeVisible())
  },
}

export const OneCutAtTheMaximum: Story = {
  args: { height: 13000 },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Becomes 2 pages. Each dashed line is a cut.')).toBeVisible()
  },
}

export const NothingToPreview: Story = {
  parameters: { msw: settingsMsw(http.get(api('/pageconversion/split'), () => new HttpResponse(null, { status: 404 }))) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('No page to preview yet.')).toBeVisible()
  },
}

export const Loading: Story = {
  parameters: { msw: settingsMsw(http.get(api('/pageconversion/split'), () => neverResolve())) },
}

export const LoadFailed: Story = {
  parameters: { msw: settingsMsw(http.get(api('/pageconversion/split'), () => failWith(500, 'The archive could not be read'))) },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText("Couldn't load the preview")).toBeVisible()
    await expect(canvas.getByText('The archive could not be read')).toBeVisible()
    await expect(canvas.queryByText('No page to preview yet.')).toBeNull()
  },
}

export const PageImageFails: Story = {
  parameters: {
    msw: settingsMsw(http.get(api('/pageconversion/preview/:fileId/:page'), () => failWith(500, 'The page could not be decoded'))),
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('Tower of the Long Night')).toBeVisible()
    await expect(await canvas.findByText(/Couldn't load the page image/)).toBeVisible()
  },
}
