import { ActionIcon, Button, Notification, Portal } from '@mantine/core'
import { plural, t } from '@lingui/core/macro'
import { useLingui } from '@lingui/react/macro'
import { createContext, use, useEffect, useId, useLayoutEffect, useRef, type CSSProperties, type FocusEvent, type ReactElement, type ReactNode } from 'react'
import { Toaster, toast } from 'sonner'
import { Thumb } from '../components/ui/Thumb'
import {
  IconAlertCircle,
  IconAlertTriangle,
  IconArrowBackUp,
  IconBook,
  IconCircleCheck,
  IconInfoCircle,
  IconX,
  type Icon,
} from './icons'
import { toastDuration, useReduceMotion } from './a11yPrefs'
import { announce } from './announce'
import { useBottomEdgePx, usePhoneBar, useWindowCovered } from './pageEdges'
import { lastPhoneSheet, phoneSheetOpen, useBehindPhoneSheet } from './phoneSheets'
import { UndoClock } from './undoClock'
import { coversOf, namesOf, UndoGroup, type KeptBy, type UndoEntry } from './undoGroup'

export interface ToastData {
  /** Showing a toast with an id that is already up replaces it in place. */
  id?: string
  title?: ReactNode
  message: ReactNode
  /** A tone token such as `var(--ok)`; none takes the accent. */
  color?: string
  icon?: ReactNode
  loading?: boolean
  /** Milliseconds on screen, or false to stay until dismissed. Settings > Accessibility can lengthen it. */
  autoClose?: number | false
  withCloseButton?: boolean
  /** Runs however the toast goes: its close button, a swipe, or `hide`. Not on timing out. */
  onClose?: () => void
  /** Runs when the toast times out. */
  onTimeout?: () => void
  /** News from the server and not the answer to a press, so it never comes up over a phone's sheet. */
  unasked?: boolean
}

export interface UndoToastData {
  /** What was acted on: a series, a saved filter. */
  name?: string
  /** What happened to it, in one line without a full stop. */
  did: string
  cover?: string | null
  /** For one action on several titles, in place of `cover`. */
  covers?: readonly (string | null | undefined)[]
  /** One action on several titles that come back one by one, in place of `name`, `cover` and `onUndo`. */
  items?: readonly { name: string; cover?: string | null; onUndo: () => unknown }[]
  /** Stands in for the cover where there is none. */
  icon?: Icon
  /**
   * May return a promise: the toast stays until it settles. When it rejects, the toast says why and
   * offers another try, so the mutation behind it needs `meta.silent`.
   */
  onUndo?: () => unknown
  /** After a run of Undo, whether or not all of it came back. */
  afterUndo?: () => void
  /** Runs once when the toast goes any other way: closed, swiped or timed out, also after an Undo that failed. */
  onKeep?: (by: KeptBy) => void
  /** The same action again, while the toast is open, joins it: `did` then speaks for all of them. */
  join?: { action: string; did: (count: number) => string }
  /** Other answers to the same question, beside Undo. Each closes the toast. */
  also?: readonly { label: string; icon: Icon; onClick: () => void }[]
  /** As for `show`: replaces the toast that has it. The replaced one's action is kept. */
  id?: string
  autoClose?: number
}

export interface NewsToastData {
  /** As for `show`: replaces the toast that has it. */
  id: string
  /** The series. */
  title: ReactNode
  news: string
  cover: string | null
  /** A tone token such as `var(--warn)`; none takes the accent. */
  color?: string
  /** A chapter that can be read now. `label` is the series, for a screen reader. */
  read?: { label: string; chapterId: number; onClick: () => void }
}

const TOAST_DURATION = 6000
/**
 * The least time a toast with a button stays: a keyboard or screen reader user first has to hear it and then
 * reach it (Alt+T). Notification timing scales it, so Longer gives more than Standard.
 */
const ACTION_DURATION = 30_000

// Sonner numbers toasts with no id itself, and `hide` takes the string `show` returned, which would
// never match a numeric id. Every toast gets a string one here instead.
let nextId = 0

/** The toasts on screen, oldest first. */
let onScreen: string[] = []
const left = (id: string) => {
  onScreen = onScreen.filter((other) => other !== id)
  draws.delete(id)
  atTop.delete(id)
}

/** Most actions close the sheet they are in. One still open after this long stays, and gets its answer above it. */
const SHEET_STAYS_MS = 120
/**
 * The ones that came up in a phone's sheet that stayed open, with the number of that sheet. They stand above it,
 * at the top of the window.
 */
const atTop = new Map<string, number>()
const AtTop = createContext<number | undefined>(undefined)
const draws = new Map<string, () => void>()

/**
 * Draws a toast, or draws it again in its place. `waits` keeps it back until no sheet is open. `answers` is for one
 * already on screen that a new press has joined.
 */
function put(
  id: string,
  node: ReactElement,
  onDismiss: () => void,
  { waits, answers }: { waits?: boolean; answers?: boolean } = {},
) {
  const draw = () =>
    toast.custom(() => <AtTop value={atTop.get(id)}>{node}</AtTop>, {
      ...(atTop.has(id) && { position: 'top-center' }),
      id,
      // Each has a clock of its own (`useHeldClock`): Sonner's can't be told to wait.
      duration: Infinity,
      onDismiss,
    })
  draws.set(id, draw)
  const again = onScreen.includes(id)
  if (!again) onScreen.push(id)
  if (phoneSheetOpen() && !waits && (!again || answers)) {
    // Another sheet may open once this one has closed, and has nothing to do with it.
    const sheet = lastPhoneSheet()
    setTimeout(() => {
      if (!onScreen.includes(id) || !phoneSheetOpen(sheet)) return
      atTop.set(id, sheet)
      draws.get(id)?.()
    }, SHEET_STAYS_MS)
  }
  draw()
}

/** The time left of the toasts that aren't Undo's, by toast id. */
const timers = new Map<string, UndoClock>()

/** Draws a toast that closes when its time is over. */
function putTimed(
  id: string,
  duration: number,
  node: (clock: UndoClock) => ReactElement,
  onGone?: (timedOut: boolean) => void,
  waits?: boolean,
) {
  let timedOut = false
  const clock = new UndoClock(duration, () => {
    timedOut = true
    toast.dismiss(id)
  })
  timers.set(id, clock)
  const onDismiss = () => {
    left(id)
    clock.stop()
    if (timers.get(id) === clock) timers.delete(id)
    onGone?.(timedOut)
  }
  put(id, node(clock), onDismiss, { waits })
}

const ERROR_TONES = new Set(['var(--danger)'])

const TONE_ICONS: Record<string, Icon> = {
  'var(--ok)': IconCircleCheck,
  'var(--danger)': IconAlertCircle,
  'var(--warn)': IconAlertTriangle,
}

/**
 * Every toast but Undo's (`showUndo`) and a series' news (`showNews`). Sonner owns the behaviour (stacking, swipe
 * to dismiss), a clock of its own the time (`useHeldClock`), and Mantine's Notification draws each toast, so a
 * toast keeps Maki's look and theme.css styles it as before. Every toast carries an icon in its tone: without one
 * Mantine draws a coloured bar down the left edge.
 *
 * Sonner's list is already a polite live region, so only an error keeps Mantine's `role="alert"`;
 * the rest would otherwise interrupt a screen reader the way an error does.
 */
function show(data: ToastData): string {
  const Tone = TONE_ICONS[data.color ?? ''] ?? IconInfoCircle
  const icon = data.loading ? undefined : (data.icon ?? <Tone size={18} />)
  const id = data.id ?? `toast-${++nextId}`
  // A loading toast stays until the call that started it replaces or hides it.
  const asked = data.autoClose ?? (data.loading ? false : TOAST_DURATION)
  // The Notification timing choice applies here, once, so no call site has to know about it.
  const duration = asked === false ? Infinity : toastDuration(asked)
  replaced(id)
  putTimed(
    id,
    duration,
    (clock) => <PlainToast data={data} icon={icon} clock={clock} onClose={() => toast.dismiss(id)} />,
    (timedOut) => (timedOut ? data.onTimeout?.() : data.onClose?.()),
    data.unasked,
  )
  return id
}

function PlainToast({ data, icon, clock, onClose }: { data: ToastData; icon: ReactNode; clock: UndoClock; onClose: () => void }) {
  const held = useHeldClock(clock)
  return (
    <Notification
      className="maki-toast"
      role={ERROR_TONES.has(data.color ?? '') ? 'alert' : 'presentation'}
      title={data.title}
      color={data.color}
      icon={icon}
      loading={data.loading}
      withCloseButton={data.withCloseButton ?? true}
      onClose={onClose}
      {...held}
    >
      {data.message}
    </Notification>
  )
}

/** A toast about a series: its cover, its title, the news, and Read when there is a chapter to read. */
function showNews(data: NewsToastData): string {
  const { id, read } = data
  replaced(id)
  putTimed(
    id,
    toastDuration(TOAST_DURATION, read ? ACTION_DURATION : undefined),
    (clock) => <NewsToast data={data} clock={clock} onClose={() => toast.dismiss(id)} />,
    undefined,
    // Nobody asked for it.
    true,
  )
  return id
}

function NewsToast({ data, clock, onClose }: { data: NewsToastData; clock: UndoClock; onClose: () => void }) {
  const { title, news, cover, color, read } = data
  const held = useHeldClock(clock)
  return (
    <div
      className="maki-toast maki-undo"
      role={ERROR_TONES.has(color ?? '') ? 'alert' : 'presentation'}
      style={color ? ({ '--undo-tone': color } as CSSProperties) : undefined}
      {...held}
    >
      <Thumb src={cover} width={34} />
      <div className="maki-undo-text">
        <span className="maki-undo-title">{title}</span>
        <span className="maki-undo-line">{news}</span>
      </div>
      {read && (
        <Button
          size="xs"
          leftSection={<IconBook size={16} />}
          aria-label={t`Read ${read.label}`}
          data-read={read.chapterId}
          onClick={() => {
            onClose()
            read.onClick()
          }}
        >
          {t({ message: 'Read', context: 'open to read' })}
        </Button>
      )}
      <ActionIcon
        className="maki-undo-close"
        variant="subtle"
        color="var(--neutral)"
        size="md"
        aria-label={t`Close`}
        onClick={onClose}
      >
        <IconX size={16} />
      </ActionIcon>
    </div>
  )
}

interface UndoShown {
  id: string
  data: UndoToastData
  group: UndoGroup
  clock: UndoClock
}

/** The Undo toasts on screen, by toast id. */
const undos = new Map<string, UndoShown>()

/** A toast is about to take the place of the one with this id, if there is one. */
function replaced(id: string) {
  timers.get(id)?.stop()
  timers.delete(id)
  const shown = undos.get(id)
  if (!shown) return
  undos.delete(id)
  shown.clock.stop()
  shown.group.keep('closed')
}

function close(shown: UndoShown, by: KeptBy) {
  shown.clock.stop()
  shown.group.keep(by)
  toast.dismiss(shown.id)
}

/** Draws the toast, or draws it again: Sonner measures a toast anew only when it is given a new one. */
function draw(shown: UndoShown, answers = false) {
  const { id } = shown
  undos.set(id, shown)
  const onDismiss = () => {
    left(id)
    if (undos.get(id) !== shown) return
    undos.delete(id)
    shown.clock.stop()
    shown.group.keep('closed')
  }
  put(id, <UndoToast shown={shown} />, onDismiss, { answers })
}

/** Under a new id at the front, since Sonner stacks toasts in the order they first came up. */
function drawInFront(shown: UndoShown) {
  if (onScreen.at(-1) !== shown.id) {
    const old = shown.id
    undos.delete(old)
    shown.id = `toast-${++nextId}`
    toast.dismiss(old)
  }
  draw(shown, true)
}

/**
 * A toast with Undo: what was acted on, what happened to it, and a button whose ring is the time
 * left. Every Undo in a toast comes through here.
 */
function showUndo(data: UndoToastData): string {
  const entries: UndoEntry[] = data.items
    ? data.items.map((item) => ({ name: item.name, covers: [item.cover], undo: item.onUndo }))
    : [{ name: data.name ?? '', covers: data.covers ?? [data.cover], undo: () => data.onUndo?.(), keep: data.onKeep }]

  if (data.join) {
    for (const shown of undos.values()) {
      if (shown.data.join?.action !== data.join.action || !shown.group.join(...entries)) continue
      shown.clock.restart()
      drawInFront(shown)
      return shown.id
    }
  }

  const id = data.id ?? `toast-${++nextId}`
  replaced(id)
  const shown: UndoShown = {
    id,
    data,
    group: new UndoGroup(entries, () => changed(shown)),
    clock: new UndoClock(toastDuration(data.autoClose ?? TOAST_DURATION, ACTION_DURATION), () => close(shown, 'timeout')),
  }
  draw(shown)
  announce(`${undoText(shown).title}. ${data.did}`)
  return id
}

function changed(shown: UndoShown) {
  const { phase } = shown.group
  // A join draws the toast itself, once its clock has started again.
  if (phase === 'open') return
  shown.clock.stop()
  if (phase !== 'undoing') shown.data.afterUndo?.()
  if (phase === 'settled') toast.dismiss(shown.id)
  else if (undos.get(shown.id) === shown) draw(shown)
  // Closed while the undo was still running: a failure brings it back.
  else if (phase === 'failed') drawInFront(shown)
}

/** The two lines of an Undo toast. */
function undoText({ data, group }: UndoShown): { title: string; line: string } {
  const { first, more } = namesOf(group.entries)
  const names = more > 0 ? plural(more, { one: `${first} and # more`, other: `${first} and # more` }) : first
  const count = group.entries.length
  if (group.phase === 'failed') {
    const { reason, restored } = group
    if (count + restored === 1) return { title: names, line: t`Undo failed: ${reason}` }
    return { title: t`${restored} came back, ${count} did not`, line: `${names}: ${reason}` }
  }
  if (count === 1 || !data.join) return { title: names, line: data.did }
  return { title: data.join.did(count), line: names }
}

/** Runs down with the clock. Steps once a second under reduced motion. */
function UndoRing({ clock }: { clock: UndoClock }) {
  const arc = useRef<SVGCircleElement>(null)
  const still = useReduceMotion()
  useLayoutEffect(() => {
    const run = arc.current?.animate([{ strokeDashoffset: '0' }, { strokeDashoffset: '100' }], {
      duration: clock.total,
      fill: 'both',
      easing: still ? `steps(${Math.max(1, Math.round(clock.total / 1000))})` : 'linear',
    })
    if (!run) return
    const follow = () => {
      run.currentTime = clock.total - clock.remaining
      if (clock.running) run.play()
      else run.pause()
    }
    follow()
    const off = clock.subscribe(follow)
    return () => {
      off()
      run.cancel()
    }
  }, [clock, still])
  return (
    <svg className="maki-undo-ring" width={18} height={18} viewBox="0 0 20 20" aria-hidden>
      <circle cx={10} cy={10} r={8} />
      <circle ref={arc} cx={10} cy={10} r={8} pathLength={100} />
    </svg>
  )
}

/** The toasts the pointer or the focus is on. While there is one, none of them runs out. */
const attended = new Set<string>()
const clocks = new Map<string, UndoClock>()
const attend = (by: string) => {
  attended.add(by)
  for (const [own, clock] of clocks) clock.hold(`${own}stack`)
}
const leave = (by: string) => {
  if (!attended.delete(by) || attended.size > 0) return
  for (const [own, clock] of clocks) clock.release(`${own}stack`)
}

/**
 * The pointer or focus on any toast, a hidden tab, or a phone's sheet over it stops its clock. Behind a sheet
 * the toast is out of sight and can't be pressed (`data-behind`).
 */
export function useHeldClock(clock: UndoClock) {
  // A toast redrawn in front is on screen twice for a moment, so each one lets go only of its own.
  const own = useId()
  const behind = useBehindPhoneSheet(use(AtTop))
  useLayoutEffect(() => {
    if (!behind) return
    clock.hold(`${own}sheet`)
    return () => clock.release(`${own}sheet`)
  }, [clock, own, behind])
  useEffect(() => {
    const hidden = () => (document.hidden ? clock.hold(`${own}tab`) : clock.release(`${own}tab`))
    hidden()
    document.addEventListener('visibilitychange', hidden)
    return () => {
      document.removeEventListener('visibilitychange', hidden)
      clock.release(`${own}tab`)
    }
  }, [clock, own])
  useEffect(() => {
    clocks.set(own, clock)
    if (attended.size > 0) clock.hold(`${own}stack`)
    return () => {
      clocks.delete(own)
      clock.release(`${own}stack`)
    }
  }, [clock, own])
  // Not with the clock: a toast replaced under the pointer has a new one, and the pointer is still there.
  useEffect(
    () => () => {
      leave(`${own}pointer`)
      leave(`${own}focus`)
    },
    [own],
  )
  return {
    'data-behind': behind || undefined,
    onPointerEnter: () => attend(`${own}pointer`),
    onPointerLeave: () => leave(`${own}pointer`),
    onPointerCancel: () => leave(`${own}pointer`),
    onFocus: () => attend(`${own}focus`),
    onBlur: (event: FocusEvent<HTMLElement>) => {
      if (!event.currentTarget.contains(event.relatedTarget)) leave(`${own}focus`)
    },
  }
}

function UndoToast({ shown }: { shown: UndoShown }) {
  const { data, group, clock } = shown
  const held = useHeldClock(clock)
  const covers = coversOf(group.entries)
  const failed = group.phase === 'failed'
  const { title, line } = undoText(shown)
  const Glyph = failed ? IconAlertCircle : (data.icon ?? IconArrowBackUp)
  return (
    // Not read out from Sonner's live region, where every join would be: `announce` says it once.
    <div className="maki-toast maki-undo" role="group" aria-label={title} aria-live="off" data-failed={failed || undefined} {...held}>
      {covers.length > 0 ? (
        <span className="maki-undo-covers">
          {covers.map((cover) => (
            <Thumb key={cover} src={cover} width={34} />
          ))}
        </span>
      ) : (
        <span className="maki-undo-icon" aria-hidden>
          <Glyph size={18} />
        </span>
      )}
      <div className="maki-undo-text" role={failed ? 'alert' : undefined} key={failed ? 'failed' : 'open'}>
        <span className="maki-undo-title">{title}</span>
        <span className="maki-undo-line">{line}</span>
      </div>
      <Button
        className="maki-undo-button"
        size="xs"
        variant="light"
        color={failed ? 'var(--danger)' : undefined}
        leftSection={!failed && Number.isFinite(clock.total) ? <UndoRing clock={clock} /> : undefined}
        loading={group.phase === 'undoing'}
        onClick={() => void group.undo()}
      >
        {failed ? t`Try again` : t`Undo`}
      </Button>
      <ActionIcon
        className="maki-undo-close"
        variant="subtle"
        color="var(--neutral)"
        size="md"
        aria-label={t`Close`}
        onClick={() => close(shown, 'closed')}
      >
        <IconX size={16} />
      </ActionIcon>
      {data.also && !failed && group.entries.length === 1 && (
        <div className="maki-undo-also">
          {data.also.map(({ label, icon: AlsoIcon, onClick }) => (
            <Button
              key={label}
              size="xs"
              variant="subtle"
              leftSection={<AlsoIcon size={16} />}
              disabled={group.phase === 'undoing'}
              onClick={() => {
                close(shown, 'closed')
                onClick()
              }}
            >
              {label}
            </Button>
          ))}
        </div>
      )}
    </div>
  )
}

/**
 * A toast its caller draws and closes, for one that changes while it is up. It keeps its own time (`actionTime`,
 * `useHeldClock`). The same id draws it again, which Sonner needs to measure it. With `front` it comes up anew before
 * the others if one lies over it, so the answer is the id it has from then on.
 */
function showOwn(id: string | null, node: ReactElement, { front, onDismiss }: { front?: boolean; onDismiss: () => void }): string {
  const again = id !== null && onScreen.includes(id) && (!front || onScreen.at(-1) === id)
  const now = again ? id : `toast-${++nextId}`
  const gone = () => {
    left(now)
    onDismiss()
  }
  put(now, node, gone, { answers: front })
  if (id !== null && !again) toast.dismiss(id)
  return now
}

/** How long a toast with a button stays once nothing happens in it any more. */
export const actionTime = () => toastDuration(TOAST_DURATION, ACTION_DURATION)

/** Import this, never `sonner` directly, so every toast goes through the same look. */
export const notifications = {
  show,
  /** Replaces the toast with `data.id`, or shows a new one when it has already gone. */
  update: show,
  hide: (id: string) => {
    toast.dismiss(id)
  },
  undo: showUndo,
  news: showNews,
  own: showOwn,
  /** Dismisses every toast. */
  clean: () => {
    // Settled here: with no toaster mounted nothing answers the dismiss, and a later one would join them.
    for (const id of [...undos.keys(), ...timers.keys()]) replaced(id)
    onScreen = []
    draws.clear()
    atTop.clear()
    toast.dismiss()
  },
}

/**
 * Mounted once, in the app shell and Storybook's provider tree. Portalled to the body as Mantine's
 * toasts were: Sonner renders in place, and a transformed ancestor (a page transition) would turn
 * its fixed position into one relative to that ancestor.
 */
export function AppToaster() {
  const { t } = useLingui()
  const edge = useBottomEdgePx()
  const bar = usePhoneBar()
  const covered = useWindowCovered()
  const below = covered ? '0px' : bar === 'none' ? `${edge}px` : `max(var(--phone-bar-h), ${edge}px)`
  return (
      <Portal>
        <Toaster
            position="bottom-right"
            duration={TOAST_DURATION}
            visibleToasts={4}
            gap={10}
            offset={{ top: 16, right: 16, bottom: `calc(16px + ${below})`, left: 16 }}
            mobileOffset={{ top: 'calc(12px + var(--safe-top))', right: 12, bottom: `calc(var(--toast-bottom) + ${below})`, left: 12 }}
            containerAriaLabel={t`Notifications`}
            className="maki-toaster"
            style={{ '--width': '440px' } as CSSProperties}
        />
      </Portal>
  )
}
