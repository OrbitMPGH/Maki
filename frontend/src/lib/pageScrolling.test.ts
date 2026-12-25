import { expect, it, vi } from 'vitest'
import { isPageScrolling } from './pageScrolling'

const main = document.createElement('div')
main.id = 'main'
main.innerHTML = '<div style="height:3000px"><button style="position:fixed;left:10px;top:10px;width:80px;height:40px"></button></div>'
const shield = document.createElement('div')
shield.className = 'scroll-shield'
shield.style.cssText = 'position:fixed;inset:0;z-index:98'
document.body.append(main, shield)

const pointer = (type: string, target: EventTarget, x = 30, y = 30, more: PointerEventInit = {}) =>
  target.dispatchEvent(new PointerEvent(type, { bubbles: true, pointerId: 1, clientX: x, clientY: y, ...more }))
const scroll = async () => {
  await vi.waitFor(() => expect(isPageScrolling()).toBe(false), { timeout: 10_000 })
  // Up for 120 ms after a scroll, which a stalled page can sit out, so it scrolls again until it sees it.
  await vi.waitFor(
    () => {
      if (!shield.hasAttribute('data-up')) window.scrollBy(0, window.scrollY > 1000 ? -100 : 100)
      expect(shield.hasAttribute('data-up')).toBe(true)
    },
    { timeout: 10_000 },
  )
}
// As in theme.css.
const style = document.createElement('style')
style.textContent = '.scroll-shield{pointer-events:none}.scroll-shield[data-up]{pointer-events:auto}'
document.head.append(style)

it('hands a click made while the page scrolls to what lies under the pointer', async () => {
  const click = vi.fn()
  main.querySelector('button')!.onclick = click
  await scroll()
  pointer('pointerdown', shield)
  pointer('pointerup', shield)
  expect(click).toHaveBeenCalledOnce()
})

it('takes a drag or a click with a modifier for no click', async () => {
  const click = vi.fn()
  main.querySelector('button')!.onclick = click
  await scroll()
  pointer('pointerdown', shield)
  pointer('pointerup', shield, 60, 30)
  await scroll()
  pointer('pointerdown', shield, 30, 30, { ctrlKey: true })
  pointer('pointerup', shield)
  expect(click).not.toHaveBeenCalled()
})
