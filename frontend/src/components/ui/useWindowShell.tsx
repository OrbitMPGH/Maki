import { useCallback, useEffect, useRef, useState, type ReactNode } from 'react'
import type { ModalProps } from '@mantine/core'
import { useKeyboardInset } from '../../lib/keyboardInset'
import { useModalHistory } from '../../lib/useModalHistory'
import { forgetTyping, isTextField, trackTyping, wouldLose, type CloseReason } from './closeGuard'
import { escapePanel, openConfirm, openPanel } from './confirmEscape'
import { DiscardQuestion } from './DiscardQuestion'
import { attachSheetDrag, resetSheet } from './sheetDrag'
import { holdsWork } from './unsavedWindows'

/** Open windows, the last one opened last. Escape goes to that one alone. */
const openWindows: object[] = []

const contentOf = (root: HTMLElement | null) =>
  root?.querySelector<HTMLElement>('.mantine-Modal-content, .mantine-Drawer-content') ?? null
const dimOf = (root: HTMLElement | null) =>
  root?.querySelector<HTMLElement>('.mantine-Modal-overlay, .mantine-Drawer-overlay') ?? null

/** Brings a field into view inside its sheet. `scrollIntoView` would move the page behind it too. */
function showField(field: HTMLElement, content: HTMLElement) {
  for (let el = field.parentElement; el && content.contains(el); el = el.parentElement) {
    if (el.scrollHeight <= el.clientHeight || !/auto|scroll/.test(getComputedStyle(el).overflowY)) continue
    const box = el.getBoundingClientRect()
    const at = field.getBoundingClientRect()
    if (at.bottom > box.bottom - 16) el.scrollTop += at.bottom - box.bottom + 16
    else if (at.top < box.top + 16) el.scrollTop += at.top - box.top - 16
    return
  }
}

export interface WindowShellOptions {
  opened: boolean
  onClose: () => void
  closeOnEscape: boolean
  /** Off, the window also refuses the swipe and Back. */
  closeOnClickOutside: boolean
  dirty: boolean | undefined
  /** Escape closes this one ahead of every other listener (see `confirmEscape`). */
  confirm?: boolean
  zIndex: ModalProps['zIndex']
  onPhone: boolean
  /** A finger can pull it down. */
  drags: boolean
  /** Back closes it: always on a phone, and on a wide window while it holds unsaved work. */
  remembers: boolean
}

/**
 * What every window and drawer shares: one way out for a swipe, a press outside, Escape, Back and the X,
 * which asks before typed text is lost, and on a phone the finger and the keyboard.
 */
export function useWindowShell({ opened, dirty, confirm = false, zIndex, onPhone, drags, remembers, ...rest }: WindowShellOptions) {
  const latest = useRef({ opened, dirty, drags, onPhone, ...rest })
  latest.current = { opened, dirty, drags, onPhone, ...rest }
  const root = useRef<HTMLElement | null>(null)
  const field = useRef<HTMLElement | null>(null)
  const unsaved = useRef(0)
  const [question, setQuestion] = useState<'typed' | 'changed' | null>(null)
  const asking = useRef(false)
  asking.current = question !== null
  const [typing, setTyping] = useState(false)
  /**
   * Whether closing would ask, kept for a wide window. There Back leaves the page and takes the window along, so
   * only unsaved work is worth an entry: every entry costs the pages Forward still had.
   */
  const [work, setWork] = useState(false)
  const lookForWork = useCallback(() => {
    const now = latest.current
    setWork(!now.onPhone && now.opened && wouldLose(root.current, now.dirty ?? (unsaved.current > 0 || undefined)))
  }, [])

  /** Answers whether the page was told to close. */
  const request = useCallback((reason: CloseReason): boolean => {
    const now = latest.current
    if (!now.opened) return true
    if (asking.current) return false
    if (!now.closeOnClickOutside && reason !== 'button' && reason !== 'escape') return false
    if (wouldLose(root.current, now.dirty ?? (unsaved.current > 0 || undefined))) {
      asking.current = true
      setQuestion(wouldLose(root.current, undefined) ? 'typed' : 'changed')
      return false
    }
    now.onClose()
    return true
  }, [])

  const attach = useCallback(
    (node: HTMLElement | null) => {
      if (!node) return
      root.current = node
      const onFocus = (event: FocusEvent) => {
        if (!(event.target instanceof Element) || !isTextField(event.target)) return
        field.current = event.target
        if (latest.current.onPhone) setTyping(true)
      }
      node.addEventListener('focusin', onFocus)
      node.addEventListener('input', lookForWork)
      const stopTracking = trackTyping(node)
      const stopDrag = attachSheetDrag(node, {
        parts: () => {
          const sheet = contentOf(node)
          return sheet && latest.current.drags && latest.current.opened && !asking.current ? { sheet, dim: dimOf(node) } : null
        },
        onClose: () => request('swipe'),
        isOpen: () => latest.current.opened,
      })
      return () => {
        node.removeEventListener('focusin', onFocus)
        node.removeEventListener('input', lookForWork)
        stopTracking()
        stopDrag()
        root.current = null
      }
    },
    [request, lookForWork],
  )
  useEffect(lookForWork, [lookForWork, opened, dirty, onPhone])

  useEffect(() => {
    if (!opened) return
    resetSheet(contentOf(root.current), dimOf(root.current))
    return () => {
      forgetTyping(root.current)
      field.current = null
      setTyping(false)
      setQuestion(null)
    }
  }, [opened])

  useEffect(() => {
    if (!opened) return
    const entry = {}
    openWindows.push(entry)
    const onKeyDown = (event: KeyboardEvent) => {
      if (event.key !== 'Escape' || event.isComposing || openWindows[openWindows.length - 1] !== entry) return
      if (!latest.current.closeOnEscape && !confirm) return
      if (event.target instanceof Element && event.target.getAttribute('data-mantine-stop-propagation') === 'true') return
      // A panel with the focus in it closes itself.
      if (event.target instanceof Node && openPanel(root.current)?.contains(event.target)) return
      if (escape()) event.stopImmediatePropagation()
    }
    /** Closes a panel open over the window first. Answers whether there was one. */
    const escape = () => {
      const panel = openPanel(root.current)
      if (panel) escapePanel(panel)
      else request('escape')
      return panel !== null
    }
    window.addEventListener('keydown', onKeyDown, { capture: true })
    const stopConfirm = confirm ? openConfirm(escape) : undefined
    return () => {
      window.removeEventListener('keydown', onKeyDown, { capture: true })
      stopConfirm?.()
      openWindows.splice(openWindows.indexOf(entry), 1)
    }
  }, [opened, confirm, request])

  // A change of page from the search over this window would take it along.
  const goOn = useRef<(() => void) | null>(null)
  useEffect(() => {
    if (!opened) return
    return holdsWork({
      atRisk: () => {
        const now = latest.current
        // A kept page keeps its windows with it.
        if (!now.opened || root.current?.closest('[data-kept-portal]')) return false
        return wouldLose(root.current, now.dirty ?? (unsaved.current > 0 || undefined))
      },
      ask: (go) => {
        goOn.current = go
        asking.current = true
        setQuestion(wouldLose(root.current, undefined) ? 'typed' : 'changed')
      },
    })
  }, [opened])

  const renew = useRef(() => {})
  renew.current = useModalHistory(opened && remembers && (onPhone || work), () => {
    if (!request('back')) return false
    // A page can decline after all; without its entry the next Back would leave the page.
    window.setTimeout(() => {
      if (latest.current.opened) renew.current()
    }, 60)
  })

  const keyboard = useKeyboardInset(opened && typing)
  useEffect(() => {
    const content = contentOf(root.current)
    if (!content) return
    if (keyboard === 0) {
      content.style.removeProperty('--keyboard')
      return
    }
    content.style.setProperty('--keyboard', `${keyboard}px`)
    if (field.current && content.contains(field.current)) showField(field.current, content)
  }, [keyboard])

  const report = useCallback(() => {
    unsaved.current++
    lookForWork()
    return () => {
      unsaved.current--
      lookForWork()
    }
  }, [lookForWork])

  const keep = () => {
    goOn.current = null
    setQuestion(null)
    // After the question has let go of the focus, and before Mantine would give it to the X.
    window.setTimeout(() => {
      if (latest.current.opened) field.current?.focus({ preventScroll: true })
    }, 0)
  }

  const dialog: ReactNode = (
    <DiscardQuestion
      question={question}
      zIndex={zIndex}
      onKeep={keep}
      onDiscard={() => {
        setQuestion(null)
        latest.current.onClose()
        const go = goOn.current
        goOn.current = null
        go?.()
      }}
    />
  )

  return { attach, request, report, dialog }
}
