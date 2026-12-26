import { useState } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { WindowedItems } from './LibraryGroupHeader'

const heightOf = (i: number) => (i % 3 === 0 ? 150 : 100)

/** Pages of 60, windowed from 120, as Discover's results are in Safari. */
function Feed() {
  const [count, setCount] = useState(60)
  return (
    <>
      <div style={{ position: 'fixed', top: 0, right: 0, zIndex: 1 }}>
        <button type="button" data-more onMouseDown={(e) => e.preventDefault()} onClick={() => setCount(120)}>
          Load more
        </button>
      </div>
      <WindowedItems items={Array.from({ length: count }, (_, i) => i)} enabled={count >= 120}>
        {(slice, innerRef) => (
          <div ref={innerRef} style={{ display: 'flex', flexDirection: 'column', gap: 10 }}>
            {slice.map((i) => (
              <button key={i} type="button" data-row={i} style={{ height: heightOf(i), flexShrink: 0 }}>
                {i}
              </button>
            ))}
          </div>
        )}
      </WindowedItems>
    </>
  )
}

const meta = {
  component: Feed,
  tags: ['ai-generated'],
} satisfies Meta<typeof Feed>

export default meta
type Story = StoryObj<typeof meta>

const frames = async (n = 3) => {
  for (let i = 0; i < n; i++) await new Promise((resolve) => requestAnimationFrame(resolve))
}

/** The second page turns windowing on: what is on screen stays, focus included, and scrolling on never shifts it. */
export const WindowingStartsMidList: Story = {
  play: async ({ canvasElement, userEvent }) => {
    const row = (i: number) => canvasElement.querySelector<HTMLElement>(`[data-row="${i}"]`)
    await waitFor(() => expect(row(59)).toBeInTheDocument())
    await userEvent.tab()
    row(40)!.focus()
    row(40)!.scrollIntoView({ block: 'center' })
    await frames()
    const kept = [row(39), row(40), row(41)]
    const top = row(40)!.getBoundingClientRect().top

    canvasElement.querySelector<HTMLElement>('[data-more]')!.click()
    await waitFor(() => expect(row(0)).not.toBeInTheDocument())
    await expect([row(39), row(40), row(41)]).toEqual(kept)
    await expect(document.activeElement).toBe(kept[1])
    await expect(row(40)!.getBoundingClientRect().top).toBeCloseTo(top, 0)

    row(40)!.blur()
    for (let step = 0; step < 20; step++) {
      const seen = [...canvasElement.querySelectorAll<HTMLElement>('[data-row]')].find(
        (el) => el.getBoundingClientRect().top > 150,
      )!
      const from = seen.getBoundingClientRect().top + window.scrollY
      window.scrollBy(0, 130)
      await frames()
      await expect(seen.getBoundingClientRect().top + window.scrollY).toBeCloseTo(from, 0)
    }
    await expect(canvasElement.querySelectorAll('[data-row]').length).toBeLessThan(40)
  },
}
