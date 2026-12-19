import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { bodyOf, withWidth } from '../../../.storybook/storyHelpers'
import { MonoValue, splitForTruncation } from './MonoValue'

const FILE = 'Lanterns Over Kasumi Vol.05 Ch.048 (Scanlator Group).cbz'
const waitTipTarget = (el: HTMLElement, sel: string) =>
  waitFor(() => { const n = el.querySelector<HTMLElement>(sel); if (!n) throw new Error('not clipped yet'); return n })
const tipOf = (el: HTMLElement) => bodyOf(el).findByRole('tooltip', { hidden: true })

const meta = { component: MonoValue, tags: ['ai-generated'], decorators: [withWidth(240)] } satisfies Meta<typeof MonoValue>
export default meta
type Story = StoryObj<typeof meta>

export const FileName: Story = {
  args: { value: FILE, full: `Lanterns Over Kasumi/${FILE}`, copy: true },
  play: async ({ canvas }) => {
    const [head, tail] = splitForTruncation(FILE)
    await expect(head + tail).toBe(FILE); await expect(tail).toBe('Ch.048 (Scanlator Group).cbz')
    const tailEl = await canvas.findByText(tail)
    await waitFor(() => expect(tailEl).toHaveClass('mono-value-tail'))
    await expect(await canvas.findByRole('button', { name: `Copy Lanterns Over Kasumi/${FILE}` })).toBeInTheDocument()
  },
}
export const FolderPath: Story = { args: { value: 'X:\\library\\manga\\Lanterns Over Kasumi', copy: true, c: 'var(--ink-3)' }, play: async ({ args }) => { await expect(splitForTruncation(args.value)[1]).toBe('\\Lanterns Over Kasumi') } }
export const SourceIdLink: Story = { args: { value: 'cddd1849-ab34-41f2-9a0e-5d1f0c2b7e61', href: 'https://example.test/series/cddd1849' }, play: async ({ canvas }) => { await expect(await canvas.findByRole('link')).toHaveAttribute('href', 'https://example.test/series/cddd1849') } }
export const ShortValue: Story = { args: { value: '12345' }, play: async ({ canvas }) => { const h = await canvas.findByText('12345'); await waitFor(() => expect(h).toHaveClass('mono-value-head')) } }
export const ClippedShowsWholeInTip: Story = {
  args: { value: FILE },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await expect(await waitTipTarget(canvasElement, '.mono-value-text[data-tip]')).toHaveAttribute('data-tip', FILE)
    await userEvent.hover(await canvas.findByText(splitForTruncation(FILE)[1]))
    const tip = await tipOf(canvasElement)
    await waitFor(() => expect(tip).toHaveAttribute('data-open'))
    await expect(tip).toHaveTextContent(FILE); await expect(tip).toHaveAttribute('data-mono')
  },
}
export const KeyboardCopyClosesTip: Story = {
  args: { value: FILE, copy: true },
  play: async ({ canvasElement, userEvent }) => {
    ;(await waitTipTarget(canvasElement, 'button[data-tip]')).focus()
    const tip = await tipOf(canvasElement)
    await waitFor(() => expect(tip).toHaveAttribute('data-open'))
    await userEvent.keyboard('{Enter}')
    await waitFor(() => expect(tip.hasAttribute('data-open') && tip.textContent?.includes(FILE)).toBe(false))
  },
}
export const FitsWithoutTip: Story = {
  args: { value: '12345' },
  play: async ({ canvasElement }) => {
    await waitFor(() => expect(canvasElement.querySelector('.mono-value-text')).not.toBeNull())
    await expect(canvasElement.querySelector('[data-tip]')).toBeNull()
  },
}
