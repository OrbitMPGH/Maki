import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { MonoValue, splitForTruncation } from './MonoValue'
import { TipLayer } from './TipLayer'

const meta = {
  component: MonoValue,
  tags: ['ai-generated'],
  decorators: [
    (Story) => (
      <div style={{ width: 240 }}>
        <Story />
      </div>
    ),
  ],
} satisfies Meta<typeof MonoValue>

export default meta
type Story = StoryObj<typeof meta>

const FILE = 'Lanterns Over Kasumi Vol.05 Ch.048 (Scanlator Group).cbz'

export const FileName: Story = {
  args: { value: FILE, full: `Lanterns Over Kasumi/${FILE}`, copy: true },
  play: async ({ canvas }) => {
    const [head, tail] = splitForTruncation(FILE)
    await expect(head + tail).toBe(FILE)
    await expect(tail).toBe('Ch.048 (Scanlator Group).cbz')
    const tailEl = await canvas.findByText(tail)
    await waitFor(() => expect(tailEl).toHaveClass('mono-value-tail'))
    await expect(await canvas.findByRole('button', { name: `Copy Lanterns Over Kasumi/${FILE}` })).toBeInTheDocument()
  },
}

export const FolderPath: Story = {
  args: { value: 'X:\\library\\manga\\Lanterns Over Kasumi', copy: true, c: 'var(--ink-3)' },
  play: async ({ args }) => {
    await expect(splitForTruncation(args.value)[1]).toBe('\\Lanterns Over Kasumi')
  },
}

export const SourceIdLink: Story = {
  args: { value: 'cddd1849-ab34-41f2-9a0e-5d1f0c2b7e61', href: 'https://example.test/series/cddd1849' },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('link')).toHaveAttribute('href', 'https://example.test/series/cddd1849')
  },
}

export const ShortValue: Story = {
  args: { value: '12345' },
  play: async ({ canvas }) => {
    const head = await canvas.findByText('12345')
    await waitFor(() => expect(head).toHaveClass('mono-value-head'))
  },
}

/** A clipped value shows the whole of itself in the app-wide tip, in the monospace face. */
export const ClippedShowsWholeInTip: Story = {
  args: { value: FILE },
  decorators: [
    (Story) => (
      <>
        <Story />
        <TipLayer />
      </>
    ),
  ],
  play: async ({ canvas, canvasElement, userEvent }) => {
    const text = await waitFor(() => {
      const el = canvasElement.querySelector<HTMLElement>('.mono-value-text[data-tip]')
      if (!el) throw new Error('not clipped yet')
      return el
    })
    await expect(text).toHaveAttribute('data-tip', FILE)
    await userEvent.hover(await canvas.findByText(splitForTruncation(FILE)[1]))
    const tip = await within(canvasElement.ownerDocument.body).findByRole('tooltip', { hidden: true })
    await waitFor(() => expect(tip).toHaveAttribute('data-open'))
    await expect(tip).toHaveTextContent(FILE)
    await expect(tip).toHaveAttribute('data-mono')
  },
}

/** Copying from the keyboard closes the path tip, so it does not sit over "Copied". */
export const KeyboardCopyClosesTip: Story = {
  args: { value: FILE, copy: true },
  decorators: [
    (Story) => (
      <>
        <Story />
        <TipLayer />
      </>
    ),
  ],
  play: async ({ canvasElement, userEvent }) => {
    const button = await waitFor(() => {
      const el = canvasElement.querySelector<HTMLElement>('button[data-tip]')
      if (!el) throw new Error('not clipped yet')
      return el
    })
    button.focus()
    const tip = await within(canvasElement.ownerDocument.body).findByRole('tooltip', { hidden: true })
    await waitFor(() => expect(tip).toHaveAttribute('data-open'))
    await userEvent.keyboard('{Enter}')
    await waitFor(() => expect(tip).not.toHaveAttribute('data-open'))
  },
}

/** A value that fits carries no tip. */
export const FitsWithoutTip: Story = {
  args: { value: '12345' },
  play: async ({ canvasElement }) => {
    await waitFor(() => expect(canvasElement.querySelector('.mono-value-text')).not.toBeNull())
    await expect(canvasElement.querySelector('[data-tip]')).toBeNull()
  },
}
