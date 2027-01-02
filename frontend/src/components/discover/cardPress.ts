import type { TouchEvent, MouseEvent } from 'react'
import type { QueryClient } from '@tanstack/react-query'
import { t } from '@lingui/core/macro'
import type { ShortlistSource } from '../../api/shortlist'
import { notifications } from '../../lib/toast'

/** A title a card stands for, for what can be done with it from the card. */
export interface CardTitle {
  providerId: string
  title: string
  cover: string | null
  savedFrom?: ShortlistSource
}

export interface CardMenuTarget extends CardTitle {
  x: number
  y: number
}

/** As long as the menus on Library's saved filters take. */
const LONG_PRESS_MS = 500
/** Further than this and the finger scrolls. */
const SLIP_PX = 10

const listeners = new Set<() => void>()
let target: CardMenuTarget | null = null

function setTarget(next: CardMenuTarget | null) {
  target = next
  for (const listener of listeners) listener()
}

export const cardMenu = {
  get: () => target,
  subscribe: (listener: () => void) => {
    listeners.add(listener)
    return () => void listeners.delete(listener)
  },
  close: () => setTarget(null),
}

/** The one finger that is down on a card. `opened` once it has brought the menu up. */
let press: { timer: number; x: number; y: number; opened: boolean } | null = null

function letGo() {
  if (press) clearTimeout(press.timer)
  press = null
}

/**
 * Handlers that open the menu of a card or row on a long press and on a right click. The page has one
 * menu (`CardMenuHost`), so a card adds no component and no subscription for it.
 */
export function cardPress(card: CardTitle) {
  const openAt = (x: number, y: number) => setTarget({ ...card, x, y })
  return {
    onContextMenu: (event: MouseEvent) => {
      event.preventDefault()
      // Android sends this for a long press as well, about when the timer ends.
      if (press?.opened) return
      if (press) {
        clearTimeout(press.timer)
        press.opened = true
      }
      openAt(event.clientX, event.clientY)
    },
    onTouchStart: (event: TouchEvent) => {
      letGo()
      if (event.touches.length > 1) return
      const { clientX: x, clientY: y } = event.touches[0]
      const started = { timer: 0, x, y, opened: false }
      started.timer = window.setTimeout(() => {
        started.opened = true
        openAt(x, y)
      }, LONG_PRESS_MS)
      press = started
    },
    onTouchMove: (event: TouchEvent) => {
      if (!press || press.opened) return
      const { clientX, clientY } = event.touches[0]
      if (Math.hypot(clientX - press.x, clientY - press.y) > SLIP_PX) letGo()
    },
    onTouchEnd: (event: TouchEvent) => {
      // The click that would follow opens the card under the menu.
      if (press?.opened) event.preventDefault()
      letGo()
    },
    onTouchCancel: letGo,
  }
}

const load = () => import('./feedbackActions')

/** Fetches what "Not for me" needs, ahead of the press. */
export const warmNotForMe = () => void load().catch(() => {})

/** {@link notForMe} from a card, whose module is part of the first download and leaves the rest out of it. */
export function passFromCard(client: QueryClient, { providerId, title, cover }: CardTitle) {
  void load().then(
    (actions) => actions.notForMe(client, { id: Number(providerId), title, cover }),
    () =>
      notifications.show({
        color: 'var(--danger)',
        message: t`This part of Maki didn't load. Check the connection and open it again.`,
      }),
  )
}
