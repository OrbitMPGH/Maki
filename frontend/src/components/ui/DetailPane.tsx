import {
  useCallback,
  useContext,
  useEffect,
  useImperativeHandle,
  useLayoutEffect,
  useRef,
  useState,
  type ComponentProps,
  type ReactNode,
  type Ref,
} from 'react'
import { createPortal } from 'react-dom'
import { ActionIcon, Button, Skeleton, Stack } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { Link } from 'react-router-dom'
import '../../styles/detail-pane.css'
import { formatNumber } from '../../format'
import { IconChevronDown, IconChevronUp, IconX, type Icon } from '../../lib/icons'
import { DUR, pacedMs } from '../../lib/motion'
import { useBottomEdgeReader } from '../../lib/pageEdges'
import { useTabState } from '../../lib/tabStage'
import { useLinger } from '../../pages/reader/useLinger'
import type { ListKey, ListPane } from '../../lib/useListKeys'
import { forgetTyping, isTextField, trackTyping, UnsavedContext, wouldLose } from './closeGuard'
import { DiscardQuestion } from './DiscardQuestion'
import { Drawer } from './Drawer'
import { OVERLAYS, TEXT_FIELDS } from './escapeClaims'
import { ListError } from './ListState'
import { Menu } from './Menu'
import { MonoValue } from './MonoValue'
import { OverflowButton } from './OverflowButton'
import { StatusDot } from './StatusDot'
import { Thumb } from './Thumb'
import { holdsWork } from './unsavedWindows'
import { WorkColumnsContext } from './WorkColumns'

export interface PaneAction {
  label: string
  icon?: Icon
  onRun: () => void
  loading?: boolean
  /** Why it can't run now. The button stays reachable and says this. */
  reason?: string
  /** It deletes or overwrites: Enter in the list only puts the focus on the button. */
  careful?: boolean
  /** Red, and always careful. */
  danger?: boolean
  /** The chapter it opens, which starts loading when the button is pointed at. */
  chapterId?: number
}

export interface PaneFact {
  label: string
  /** Text, or a pill. */
  value?: ReactNode
  /** A file or folder, which wraps between its parts and can be copied. */
  path?: string
  /** States with their words, one per line. `tone` as in `StatusDot`. */
  dots?: { tone: string; label: ReactNode; live?: boolean }[]
}

export interface DetailPaneProps {
  /** For `useListKeys`. */
  ref?: Ref<ListPane>
  opened: boolean
  /** The row it shows. The same key keeps the content, another one replaces it. */
  itemKey: ListKey | null
  /** What the panel is, for a screen reader: "File details". */
  label: string
  /** Close, Escape, Back and the swipe, once typed text is safe. */
  onClose: () => void
  /** Where the focus goes after closing: `focus` of `useListKeys`. */
  returnFocus?: () => void
  /** What the row already knows, so it is there while the rest loads. */
  head?: {
    /** Null draws the brand tile. Left out, there is no cover. */
    cover?: string | null
    title: ReactNode
    line?: ReactNode
    /** Makes the title a link. */
    to?: string
  }
  lead?: {
    /** What is wrong, in one sentence. */
    title?: ReactNode
    text?: ReactNode
    action?: PaneAction
    second?: PaneAction
    /** `Menu.Item`s for the rest. */
    menu?: ReactNode
  }
  facts?: PaneFact[]
  children?: ReactNode
  foot?: {
    /** Its place in the whole list, from 1. Left out while the list doesn't hold it. */
    at?: number
    total?: number
    onStep: (by: 1 | -1) => void
    /** What the buttons are called: "Previous file", "Next file". */
    previous: string
    next: string
  }
  /** The body isn't this row's yet: a skeleton stands in for everything under the head. */
  loading?: boolean
  /** The load failed. Stands in for everything under the head. */
  failed?: ComponentProps<typeof ListError>
  /** Unsaved work the panel can't see. Without it the text fields and `useUnsaved` tell. */
  dirty?: boolean
}

function ActionButton({ action, main, ref }: { action: PaneAction; main?: boolean; ref?: Ref<HTMLButtonElement> }) {
  const { label, icon: ActionIconGlyph, onRun, loading, reason, danger, chapterId } = action
  return (
    <Button
      ref={ref}
      size="xs"
      variant={main ? 'filled' : 'default'}
      color={danger && main ? 'var(--danger)' : undefined}
      c={danger && !main ? 'var(--danger)' : undefined}
      leftSection={ActionIconGlyph && <ActionIconGlyph size={16} />}
      loading={loading}
      aria-disabled={reason ? true : undefined}
      data-disabled={reason ? true : undefined}
      data-tip={reason}
      data-read={chapterId}
      onClick={reason ? undefined : onRun}
    >
      {label}
    </Button>
  )
}

/** The question gives the focus back from a 10 ms timer, which must not land after what `go` does with it. */
const QUESTION_LEAVES_MS = 50

type ContentProps = Pick<DetailPaneProps, 'itemKey' | 'head' | 'lead' | 'facts' | 'children' | 'loading' | 'failed'>

function Parts({ head, lead, facts, children, loading, failed, mainRef }: ContentProps & { mainRef: Ref<HTMLButtonElement> }) {
  const { t } = useLingui()
  const [waited, setWaited] = useState(loading)
  if (loading && !waited) setWaited(true)
  return (
    <>
      <div className="detail-pane-head">
        {head?.cover !== undefined && <Thumb src={head.cover} width={44} aria-hidden />}
        {head && (
          <div className="detail-pane-head-text">
            <h2 className="detail-pane-title">{head.to ? <Link to={head.to}>{head.title}</Link> : head.title}</h2>
            {head.line && <div className="detail-pane-line">{head.line}</div>}
          </div>
        )}
      </div>
      <div className="detail-pane-scroll" aria-busy={loading || undefined}>
        {loading ? (
          <div className="detail-pane-part delayed-fallback">
            <Stack gap="md" aria-hidden>
              <Skeleton h={14} w="70%" />
              <Skeleton h={30} w="45%" />
              <Skeleton h={10} />
              <Skeleton h={10} w="85%" />
              <Skeleton h={10} w="60%" />
            </Stack>
          </div>
        ) : failed ? (
          <div className="detail-pane-part">
            <ListError {...failed} />
          </div>
        ) : (
          <div className={waited ? 'mv-fade' : undefined}>
            {lead && (
              <div className="detail-pane-part">
                {lead.title && <div className="detail-pane-lead-title">{lead.title}</div>}
                {lead.text && <div className="detail-pane-lead-text">{lead.text}</div>}
                {(lead.action || lead.second || lead.menu) && (
                  <div className="detail-pane-actions">
                    {lead.action && <ActionButton action={lead.action} main ref={mainRef} />}
                    {lead.second && <ActionButton action={lead.second} />}
                    {lead.menu && (
                      <Menu position="bottom-end" withinPortal>
                        <Menu.Target>
                          <OverflowButton size={30} />
                        </Menu.Target>
                        <Menu.Dropdown>{lead.menu}</Menu.Dropdown>
                      </Menu>
                    )}
                  </div>
                )}
              </div>
            )}
            {facts && facts.length > 0 && (
              <dl className="detail-pane-part detail-pane-facts" aria-label={t`Details`}>
                {facts.map(({ label, value, path, dots }) => (
                  <div key={label}>
                    <dt>{label}</dt>
                    <dd>
                      {value}
                      {path !== undefined && (
                        <span className="detail-pane-path" dir="ltr">
                          <MonoValue value={path} wrap copy />
                        </span>
                      )}
                      {dots && (
                        <span className="detail-pane-dots">
                          {dots.map((dot, i) => (
                            <StatusDot key={i} tone={dot.tone} live={dot.live}>
                              {dot.label}
                            </StatusDot>
                          ))}
                        </span>
                      )}
                    </dd>
                  </div>
                ))}
              </dl>
            )}
            {children && <div className="detail-pane-part">{children}</div>}
          </div>
        )}
      </div>
    </>
  )
}

/** The part that changes with the row: the new content fades in while the old one fades out behind it. */
function Content({ mainRef, ...props }: ContentProps & { mainRef: Ref<HTMLButtonElement> }) {
  const { itemKey } = props
  const last = useRef(props)
  const changedAt = useRef(-Infinity)
  const [swap, setSwap] = useState<{ key: ListKey | null; old: ContentProps | null; fades: boolean }>({
    key: itemKey,
    old: null,
    fades: false,
  })
  if (swap.key !== itemKey) {
    // While a key is held the rows go by faster than a fade, which would only flicker.
    const now = performance.now()
    const calm = now - changedAt.current > pacedMs(DUR.slide)
    changedAt.current = now
    setSwap({ key: itemKey, old: calm ? last.current : null, fades: calm })
  }
  useLayoutEffect(() => {
    last.current = props
  })
  // Taken off after it ran, or it would run again when the panel changes its form.
  useEffect(() => {
    if (!swap.fades) return
    const id = window.setTimeout(() => setSwap((now) => ({ ...now, old: null, fades: false })), pacedMs(DUR.slide))
    return () => window.clearTimeout(id)
  }, [swap.key, swap.fades])

  return (
    <>
      {swap.old && (
        <div key={String(swap.old.itemKey)} className="detail-pane-layer mv-fade-out" data-old="" aria-hidden inert>
          <Parts {...swap.old} mainRef={null} />
        </div>
      )}
      <div key={String(itemKey)} className={swap.fades ? 'detail-pane-layer mv-fade' : 'detail-pane-layer'}>
        <Parts {...props} mainRef={mainRef} />
      </div>
    </>
  )
}

function Foot({ at, total: count, onStep, previous, next }: NonNullable<DetailPaneProps['foot']>) {
  const position = at === undefined ? null : formatNumber(at)
  const button = (by: 1 | -1, label: string, off: boolean) => (
    <ActionIcon
      size={30}
      variant="default"
      aria-label={label}
      data-tip={label}
      aria-disabled={off || undefined}
      data-disabled={off || undefined}
      onClick={off ? undefined : () => onStep(by)}
    >
      {by === 1 ? <IconChevronDown size={16} /> : <IconChevronUp size={16} />}
    </ActionIcon>
  )
  const total = count === undefined ? null : formatNumber(count)
  return (
    <div className="detail-pane-foot">
      <span className="detail-pane-foot-at tnum">
        {position !== null && (total !== null ? <Trans>{position} of {total}</Trans> : position)}
      </span>
      {button(-1, previous, at === 1)}
      {button(1, next, at !== undefined && at === count)}
    </div>
  )
}

/** Where the content stands right now. The element itself moves, so its fields keep what is typed in them. */
function Place({ host, onPlace }: { host: HTMLElement; onPlace: (here: boolean) => void }) {
  const ref = useRef<HTMLDivElement>(null)
  useLayoutEffect(() => {
    ref.current?.append(host)
    onPlace(true)
    return () => onPlace(false)
  }, [host, onPlace])
  return <div ref={ref} className="detail-pane-place" />
}

function Beside({ label, leaves, children }: { label: string; leaves: boolean; children: ReactNode }) {
  const ref = useRef<HTMLElement>(null)
  useBottomEdgeReader(ref)
  return (
    <section
      ref={ref}
      className={leaves ? 'detail-pane mv-fade-out' : 'detail-pane mv-fade'}
      aria-label={label}
      aria-hidden={leaves || undefined}
      inert={leaves}
      tabIndex={-1}
    >
      {children}
    </section>
  )
}

/** What the browser forgets about an element that moves: its focus and how far its parts have scrolled. */
function rememberPlace(host: HTMLElement) {
  const { activeElement } = document
  const active = activeElement instanceof HTMLElement && host.contains(activeElement) ? activeElement : null
  const scrolled = [...host.querySelectorAll('*')].filter((el) => el.scrollTop > 0).map((el) => [el, el.scrollTop] as const)
  return () => {
    for (const [el, top] of scrolled) el.scrollTop = top
    if (!active) return
    active.focus({ preventScroll: true })
    // A drawer that opens gives the focus to its first control a moment later, or to what is marked.
    active.setAttribute('data-autofocus', '')
    window.setTimeout(() => active.removeAttribute('data-autofocus'), 100)
  }
}

/**
 * The details of the row that is picked in a list, inside `WorkColumns`. Where the columns stand beside each
 * other it takes the side column's place, covers nothing and leaves the focus in the list. On a narrower page
 * it is a drawer, on a phone a sheet. When the page's width changes while it is open it changes its form and
 * keeps its content.
 *
 * Closing it, and picking another row through `useListKeys`, asks before typed text is lost.
 */
export function DetailPane({ ref, ...props }: DetailPaneProps) {
  const { opened, label, onClose, dirty } = props
  const { t } = useLingui()
  const { beside, slot } = useContext(WorkColumnsContext)
  const [host] = useState(() => {
    const el = document.createElement('div')
    el.className = 'detail-pane-host'
    return el
  })
  const main = useRef<HTMLButtonElement>(null)
  const field = useRef<HTMLElement | null>(null)
  const [question, setQuestion] = useState<{ kind: 'typed' | 'changed'; go: () => void } | null>(null)
  const [reports, setReports] = useState(0)
  const report = useCallback(() => {
    setReports((n) => n + 1)
    return () => setReports((n) => n - 1)
  }, [])
  const known = dirty ?? (reports > 0 || undefined)

  // On its way out a drawer still shows what it had, though the page has no row any more.
  const kept = useRef(props)
  if (opened) kept.current = props
  const shown = opened ? props : kept.current

  const latest = useRef({ props, beside, known, asking: false })
  latest.current = { props, beside, known, asking: question !== null }

  // The content lives as long as the panel is open somewhere, also between two forms.
  const [held, setHeld] = useState(false)
  const restore = useRef<(() => void) | null>(null)
  const onPlace = useCallback(
    (here: boolean) => {
      if (here) {
        restore.current?.()
        restore.current = null
        setHeld(true)
      } else if (latest.current.props.opened) restore.current = rememberPlace(host)
      else setHeld(false)
    },
    [host],
  )

  useEffect(() => {
    const onFocus = (event: FocusEvent) => {
      if (event.target instanceof Element && isTextField(event.target)) field.current = event.target
    }
    host.addEventListener('focusin', onFocus)
    const stopTracking = trackTyping(host)
    return () => {
      host.removeEventListener('focusin', onFocus)
      stopTracking()
    }
  }, [host])

  const leave = useCallback(
    (go: () => void) => {
      const { props, known, asking } = latest.current
      if (asking) return
      if (props.opened && wouldLose(host, known)) setQuestion({ kind: wouldLose(host, undefined) ? 'typed' : 'changed', go })
      else go()
    },
    [host],
  )
  const close = useCallback(() => leave(() => latest.current.props.onClose()), [leave])
  // As a drawer it is a window, which answers for itself.
  const standsBeside = opened && beside === true
  useEffect(() => {
    if (!standsBeside) return
    return holdsWork({ atRisk: () => latest.current.props.opened && wouldLose(host, latest.current.known), ask: leave })
  }, [standsBeside, host, leave])

  useImperativeHandle(
    ref,
    () => ({
      get beside() {
        return latest.current.beside === true
      },
      leave,
      enter: (key) => {
        const { opened, itemKey, loading, failed, lead } = latest.current.props
        if (!opened || loading || failed || itemKey !== key) return
        const action = lead?.action
        // Without a main action the keyboard still gets into the panel, past the rest of the list.
        if (!action) host.closest<HTMLElement>('.detail-pane')?.focus({ preventScroll: true })
        else if (action.careful || action.danger || action.reason) main.current?.focus({ preventScroll: true })
        else if (!action.loading) action.onRun()
      },
    }),
    [host, leave],
  )

  // On the document, so it comes before the selection bar, which listens on the window and lets a used key be.
  const here = useTabState() === 'here'
  const escapes = opened && here && beside === true
  useEffect(() => {
    if (!escapes) return
    const onKeyDown = (event: KeyboardEvent) => {
      if (event.key !== 'Escape' || event.defaultPrevented || event.isComposing) return
      const target = event.target instanceof Element ? event.target : null
      if (target?.matches(TEXT_FIELDS) && !host.contains(target)) return
      if (document.querySelector(OVERLAYS)) return
      event.preventDefault()
      close()
    }
    document.addEventListener('keydown', onKeyDown)
    return () => document.removeEventListener('keydown', onKeyDown)
  }, [escapes, host, close])

  const wasOpened = useRef(opened)
  useEffect(() => {
    if (wasOpened.current === opened) return
    wasOpened.current = opened
    if (opened) return
    forgetTyping(host)
    field.current = null
    const { activeElement } = document
    if (activeElement === document.body || host.contains(activeElement) || activeElement?.closest('.detail-pane-drawer')) latest.current.props.returnFocus?.()
  }, [opened, host])

  // It fades out over the list, which takes the column back at once (work-columns.css).
  const standing = useLinger(opened, pacedMs(DUR.fast))
  const place = <Place host={host} onPlace={onPlace} />
  const { foot } = shown
  return (
    <>
      {held &&
        createPortal(
          <UnsavedContext.Provider value={report}>
            <ActionIcon
              className="detail-pane-close"
              size={30}
              variant="subtle"
              color="var(--neutral)"
              aria-label={t`Close`}
              onClick={close}
            >
              <IconX size={18} />
            </ActionIcon>
            <Content
              itemKey={shown.itemKey}
              head={shown.head}
              lead={shown.lead}
              facts={shown.facts}
              loading={shown.loading}
              failed={shown.failed}
              mainRef={main}
            >
              {shown.children}
            </Content>
            {foot && <Foot {...foot} />}
          </UnsavedContext.Provider>,
          host,
        )}
      {beside && standing && slot && createPortal(<Beside label={label} leaves={!opened}>{place}</Beside>, slot)}
      {beside === false && (
        <Drawer
          opened={opened}
          onClose={onClose}
          position="right"
          size="md"
          withCloseButton={false}
          returnFocus={false}
          dirty={known}
          classNames={{ content: 'detail-pane-drawer', body: 'detail-pane-drawer-body' }}
          attributes={{ content: { 'aria-label': label } }}
        >
          {place}
        </Drawer>
      )}
      <DiscardQuestion
        question={question?.kind ?? null}
        onKeep={() => {
          setQuestion(null)
          // After the question has let go of the focus.
          window.setTimeout(() => field.current?.isConnected && field.current.focus({ preventScroll: true }), 0)
        }}
        onDiscard={() => {
          forgetTyping(host)
          setQuestion(null)
          window.setTimeout(() => question?.go(), QUESTION_LEAVES_MS)
        }}
      />
    </>
  )
}
