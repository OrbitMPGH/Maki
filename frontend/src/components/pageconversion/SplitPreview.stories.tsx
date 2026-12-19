import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { emptyApi, getFail, getHang } from '../../../.storybook/mocks/api'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import { noText, seeText, textPlay } from '../../../.storybook/storyHelpers'
import { SplitPreview } from './SplitPreview'

const meta = { component: SplitPreview, tags: ['ai-generated'], parameters: { msw: settingsMsw() }, args: { height: 5000 } } satisfies Meta<typeof SplitPreview>
export default meta
type Story = StoryObj<typeof meta>
const mswOf = (...h: Parameters<typeof settingsMsw>) => ({ msw: settingsMsw(...h) })

export const CutsInTheGutters: Story = {
  play: async ({ canvas }) => {
    await seeText(canvas, 'Tower of the Long Night', /Ch\.41, page 4, 15,?200 px tall/, 'Becomes 4 pages. Each dashed line is a cut.')
    await waitFor(() => expect(canvas.getAllByTestId('split-cut')).toHaveLength(3))
    await expect(await canvas.findByRole('img', { name: 'Tallest page' })).toBeInTheDocument()
  },
}
export const CutsBelowTheFold: Story = {
  play: async ({ canvas }) => {
    const strip = await canvas.findByRole('group', { name: 'Tallest page with its cuts' })
    await seeText(canvas, '3 more cuts below')
    const scrollTo = (y: number) => { strip.scrollTop = y; strip.dispatchEvent(new Event('scroll')) }
    scrollTo(1000)
    await seeText(canvas, '2 more cuts below')
    scrollTo(strip.scrollHeight)
    await waitFor(() => expect(canvas.getByText(/more cuts? below/)).not.toBeVisible())
  },
}
export const OneCutAtTheMaximum: Story = { args: { height: 13000 }, play: textPlay('Becomes 2 pages. Each dashed line is a cut.') }
export const NothingToPreview: Story = { parameters: mswOf(emptyApi('get', '/pageconversion/split', 404)), play: textPlay('No page to preview yet.') }
export const Loading: Story = { parameters: mswOf(getHang('/pageconversion/split')) }
export const LoadFailed: Story = {
  parameters: mswOf(getFail('/pageconversion/split', 500, 'The archive could not be read')),
  play: async ({ canvas }) => { await seeText(canvas, "Couldn't load the preview", 'The archive could not be read'); await noText(canvas, 'No page to preview yet.') },
}
export const PageImageFails: Story = {
  parameters: mswOf(getFail('/pageconversion/preview/:fileId/:page', 500, 'The page could not be decoded')),
  play: textPlay('Tower of the Long Night', /Couldn't load the page image/),
}
