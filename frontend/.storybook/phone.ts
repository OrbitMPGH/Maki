import { expect, waitFor } from 'storybook/test'

const sizes = {
  phone: { name: '390 x 844', type: 'mobile' as const, styles: { width: '390px', height: '844px' } },
  smallPhone: { name: '320 x 568', type: 'mobile' as const, styles: { width: '320px', height: '568px' } },
  phoneOnItsSide: { name: '700 x 390', type: 'mobile' as const, styles: { width: '700px', height: '390px' } },
}

/** Puts a story on a phone. Spread the parts: `globals: phone.globals`, `parameters: { ...phone.parameters }`. */
export const onPhone = (size: keyof typeof sizes = 'phone') => ({
  globals: { viewport: { value: size, isRotated: false } },
  parameters: { viewport: { options: sizes } },
})

/** Scrolls as a hand does, which is what the strip listens for. */
export async function scrollByHand(top: number) {
  window.dispatchEvent(new WheelEvent('wheel'))
  window.scrollTo(0, top)
  await waitFor(() => expect(Math.round(window.scrollY)).toBe(top))
  await new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(resolve)))
}

/** A finger that goes down on `el`, moves by this much in a few steps and lets go. */
export function swipeDown(el: Element, by: number) {
  const box = el.getBoundingClientRect()
  const x = box.left + box.width / 2
  const y = box.top + box.height / 2
  const send = (type: string, dy: number) =>
    el.dispatchEvent(
      new PointerEvent(type, { bubbles: true, cancelable: true, pointerId: 1, pointerType: 'touch', isPrimary: true, clientX: x, clientY: y + dy }),
    )
  // A story has no real finger to capture.
  const capture = Element.prototype.setPointerCapture
  Element.prototype.setPointerCapture = () => {}
  try {
    send('pointerdown', 0)
    for (const share of [0.1, 0.4, 0.7, 1]) send('pointermove', by * share)
    send('pointerup', by)
  } finally {
    Element.prototype.setPointerCapture = capture
  }
}
