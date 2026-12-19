import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { rolePlay, seeRole, seeText, textPlay, withBox } from '../../../.storybook/storyHelpers'
import NoteBody from './NoteBody'

const meta = {
  component: NoteBody, tags: ['ai-generated'], args: { text: 'Plain text.' }, decorators: [withBox({ maxWidth: 420, padding: 16 })],
} satisfies Meta<typeof NoteBody>
export default meta
type Story = StoryObj<typeof meta>

const SPOILER_BTN = 'Spoiler, press to reveal'

export const PlainText: Story = {
  args: { text: 'The tea cups come back later.\nSecond line keeps its break.' },
  play: textPlay(/The tea cups come back later/),
}
export const Links: Story = {
  args: { text: 'Notes at https://example.com/notes, and also (http://example.org/page).' },
  play: async ({ canvas }) => {
    const first = await seeRole(canvas, 'link', 'https://example.com/notes')
    await expect(first).toHaveAttribute('href', 'https://example.com/notes')
    await expect(first).toHaveAttribute('target', '_blank')
    await expect(first).toHaveAttribute('rel', 'noopener noreferrer nofollow')
    await seeRole(canvas, 'link', 'http://example.org/page')
  },
}
export const Spoiler: Story = {
  args: { text: 'She wins. ||The scarf was hers all along.|| Wild.' },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const spoiler = await canvas.findByRole('button', { name: SPOILER_BTN })
    const content = canvasElement.querySelector('.note-spoiler-content')
    await expect(content).not.toBeNull()
    await userEvent.click(spoiler)
    await waitFor(() => expect(canvas.queryByRole('button', { name: SPOILER_BTN })).toBeNull())
    await seeText(canvas, 'The scarf was hers all along.')
    await expect(canvasElement.querySelector('.note-spoiler-content')).toBe(content)
  },
}
export const SpoilerFromKeyboard: Story = {
  args: { text: '||Hidden||' },
  play: async ({ canvas, userEvent }) => {
    await userEvent.tab()
    await waitFor(() => expect(canvas.getByRole('button', { name: SPOILER_BTN })).toHaveFocus())
    await userEvent.keyboard('{Enter}')
    await seeText(canvas, 'Hidden')
  },
}
export const EmptySpoiler: Story = { args: { text: 'Before |||| after' }, play: rolePlay('button', SPOILER_BTN) }
export const MarkupStaysText: Story = {
  args: { text: '<img src=x onerror=alert(1)> <b>bold</b>' },
  play: async ({ canvas, canvasElement }) => { await seeText(canvas, /<b>bold<\/b>/); await expect(canvasElement.querySelector('img')).toBeNull() },
}
