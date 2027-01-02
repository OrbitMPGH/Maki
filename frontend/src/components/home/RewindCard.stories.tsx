import type { Meta, StoryObj } from '@storybook/react-vite'
import { useState } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api } from '../../../.storybook/mocks/api'
import { fullYear, rewindCard } from '../../../.storybook/mocks/rewind'
import { REWIND_CARD_KEY, type RewindCardDto } from '../../api/rewind'
import { RewindCard } from './RewindCard'

/** The card only asks for its state around New Year, so the stories put it in the cache. */
function InSeason({ card }: { card: RewindCardDto }) {
  const queryClient = useQueryClient()
  useState(() => queryClient.setQueryData(REWIND_CARD_KEY, card))
  return <RewindCard enabled={false} />
}

const meta = {
  component: InSeason,
  tags: ['ai-generated'],
  args: { card: rewindCard },
  parameters: { layout: 'padded' },
} satisfies Meta<typeof InSeason>

export default meta
type Story = StoryObj<typeof meta>

export const Offer: Story = {
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('heading', { name: 'Your 2026 is ready' })).toBeVisible()
    await expect(canvas.getByRole('button', { name: 'Play Rewind' })).toBeEnabled()
  },
}

export const OnAPhone: Story = {
  ...Offer,
  globals: { viewport: { value: 'mobile2', isRotated: false } },
}

export const Halfway: Story = {
  args: { card: { ...rewindCard, page: 'race' } },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('button', { name: 'Keep watching' })).toBeVisible()
  },
}

export const PutAwayAndBack: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Not now' }))
    await expect(canvas.queryByRole('heading', { name: 'Your 2026 is ready' })).toBeNull()
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.click(await body.findByRole('button', { name: /Undo/ }))
    await expect(await canvas.findByRole('heading', { name: 'Your 2026 is ready' })).toBeVisible()
  },
}

/** Closing Rewind leads back to the card, which then goes on where it was left. */
export const PlaysAndComesBack: Story = {
  play: async ({ canvas, canvasElement, userEvent }) => {
    const slow = { timeout: 8000 }
    await userEvent.click(await canvas.findByRole('button', { name: 'Play Rewind' }))
    const body = within(canvasElement.ownerDocument.body)
    const dialog = await body.findByRole('dialog', { name: '2026 Rewind' }, slow)
    await waitFor(() => expect(dialog).toHaveAttribute('data-open'), slow)
    await userEvent.keyboard('{ArrowRight}')
    await waitFor(() => expect(dialog.dataset.page).toBe('open'), slow)
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(body.queryByRole('dialog')).toBeNull(), slow)
    await expect(await canvas.findByRole('button', { name: 'Keep watching' })).toHaveFocus()
  },
}

/** The reads were removed after the card was offered: a year with nothing in it cannot be played. */
export const NothingReadAnyMore: Story = {
  parameters: { msw: [http.get(api('/stats/rewind'), () => HttpResponse.json({ ...fullYear(2026), reads: [], chapters: 0 }))] },
  play: async ({ canvas }) => {
    await waitFor(() => expect(canvas.queryByRole('heading', { name: 'Your 2026 is ready' })).toBeNull())
  },
}
