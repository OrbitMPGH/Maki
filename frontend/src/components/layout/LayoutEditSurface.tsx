import {
  Fragment, startTransition, useEffect, useId, useLayoutEffect, useRef, useState, type KeyboardEvent,
  type PointerEvent as ReactPointerEvent, type ReactNode,
} from 'react'
import { useReduceMotion } from '../../lib/a11yPrefs'
import { DUR, EASE_CSS, pacedMs } from '../../lib/motion'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { t as now } from '@lingui/core/macro'
import type { MessageDescriptor } from '@lingui/core'
import { ActionIcon, Button, Drawer, Group, Popover, Text, VisuallyHidden } from '@mantine/core'
import { DelayedLoader } from '../ui/DelayedLoader'
import { LazyOverlay } from '../LazyOverlay'
import { useKeptValue } from '../../lib/useKeptValue'
import { useMediaQuery } from '@mantine/hooks'
import { okToast } from '../../lib/toast'
import {
  IconCompass, IconEye, IconEyeOff, IconFilter, IconGripVertical, IconLayoutDashboard, IconLibrary, IconPlus, IconSettings, IconX,
  type Icon,
} from '../../lib/icons'
import { isRailKey, railIdOf, useSavePageLayout, type PageSection } from '../../api/hooks'
import { RAIL_SOURCE_LABELS, useCustomRailItems, useDeleteCustomRail, type CustomRail, type CustomRailPlacement } from '../../api/customRails'
import { useLabel } from '../../i18n-context'
import { pendingScrollRestore } from '../../lib/navHistory'
import { onPageScroll, pageScrollTop, pageScroller, pageViewportHeight, scrollPageTo } from '../../lib/pageScroll'
import { SectionErrorBoundary } from '../SectionErrorBoundary'
import { CustomRailEditor, type CustomRailDraft } from '../rails/CustomRailEditor'
import { DeleteRailDialog } from '../rails/DeleteRailDialog'
import { ModalHeading } from '../ui/ModalShell'
import { sectionVisible, type SectionRegistry } from './pageLayout'
import { SectionSettings } from './SectionSettings'
import type { LayoutDraft } from './useLayoutDraft'
import { Tooltip } from '../ui/Tooltip'

const RAIL_ICONS = { library: IconLibrary, recommendations: IconCompass, catalogue: IconFilter }
const EDIT_SCALE = 0.85
const ROW_CAP = 220
const SHRINK_MS = 440
const DRAG_THRESHOLD = 6
const EDGE = 96
const LIFT = 1.012
const clamp = (v: number, lo: number, hi: number) => Math.min(hi, Math.max(lo, v))

function barBottom(): number { return Math.max(0, document.querySelector('.layout-edit-bar')?.getBoundingClientRect().bottom ?? 0) }

function maxScroll(): number {
  const el = pageScroller()
  if (el) return el.scrollHeight - el.clientHeight
  return document.documentElement.scrollHeight - window.innerHeight
}
interface View { e: number; sc: number }
const FULL: View = { e: 0, sc: 1 }
const EDIT: View = { e: 1, sc: EDIT_SCALE }
interface Slab { el: HTMLElement; key: string; top: number; h: number; left: number; dy: number }
interface Drag {
  me: Slab; others: Slab[]; from: number; k: number; s: number[]; gap: number; listTop: number; containerTop: number; total: number;
  grabY: number; startX: number; startY: number; px: number; py: number; top: number; armTop: boolean; armBottom: boolean; last: number;
  edgeSince: number; raf: number; dropping: boolean;
}
export interface LayoutEditSurfaceProps {
  page: 'home' | 'discover'; placement: CustomRailPlacement; registry: SectionRegistry; editing: boolean; draft: LayoutDraft | null;
  sections: PageSection[]; rails: CustomRail[]; railLimit: number; render: (key: string) => ReactNode; summary?: (key: string) => ReactNode;
  preview?: (key: string) => (string | null)[]; unavailable?: (key: string) => MessageDescriptor | null;
  panelHint?: (sectionKey: string, panelKey: string) => MessageDescriptor | null;
  optionHint?: (sectionKey: string, optionKey: string) => MessageDescriptor | null; onExit: () => void;
}
interface Selection { key: string; x: number; y: number; w?: number; h?: number }
const IDLE_DRAFT: LayoutDraft = { sections: [], baseline: [], changes: 0, set: () => {}, update: () => {}, move: () => {} }

export function LayoutEditSurface({
  page,
  placement,
  registry,
  editing,
  draft: maybeDraft,
  sections: viewSections,
  rails,
  railLimit,
  render,
  summary,
  preview,
  unavailable,
  panelHint,
  optionHint,
  onExit,
}: LayoutEditSurfaceProps) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const reduceMotion = useReduceMotion()
  const sheet = useMediaQuery('(max-width: 47.9375em)', false, { getInitialValueInEffect: false })
  const save = useSavePageLayout()
  const editActive = editing && maybeDraft != null
  const draft = maybeDraft ?? IDLE_DRAFT
  const sections = editActive ? draft.sections : viewSections
  const [selected, setSelected] = useState<Selection | null>(null)
  const [adding, setAdding] = useState<{ at: number | null } | null>(null)
  const [pendingRail, setPendingRail] = useState< { id: number; at: number | null } | null>(null)
  const [editingRail, setEditingRail] = useState<CustomRail | null>(null)
  const [deletingRail, setDeletingRail] = useState<CustomRail | null>(null)
  const [created, setCreated] = useState<Set<number>>(() => new Set())
  const deleteRail = useDeleteCustomRail()
  const discardCreated = useRef(false)
  const leaveDone = useRef<(() => void) | null>(null)
  const [announcement, setAnnouncement] = useState('')
  const [scrollKey, setScrollKey] = useState<string | null>(null)
  const [moving, setMoving] = useState< { key: string; position: number } | null>(null)
  const framesRef = useRef<HTMLDivElement>(null)
  const slotRef = useRef<HTMLDivElement>(null)
  const addBtnRef = useRef<HTMLButtonElement>(null)
  const view = useRef<View>(FULL)
  const anim = useRef<{ finish: () => void; cancel: () => void } | null>(null)
  const flipAnims = useRef<Animation[]>([])
  const dragRef = useRef<Drag | null>(null)
  const dragEndedAt = useRef(0)
  const clearAfterCommit = useRef(false)
  const flip = useRef<  { before: Map<string, number>; keep: string; focus: boolean; highlight: boolean; reveal: boolean; addBefore: number | null } | null>(null)
  const leaving = useRef(false)
  const leaveAfterRender = useRef(false)
  const saving = useRef(false)
  const afterDrop = useRef<'done' | 'cancel' | null>(null)
  const dropTimer = useRef(0)
  const dragStop = useRef<(() => void) | null>(null)
  const editRef = useRef(editActive)
  editRef.current = editActive
  const barRef = useRef<HTMLDivElement>(null)
  const barSpace = useRef(0)
  const dirty = draft.changes > 0
  useEffect(() => {
    if (!dirty) return
    const warn = (e: BeforeUnloadEvent) => e.preventDefault()
    window.addEventListener('beforeunload', warn)
    return () => window.removeEventListener('beforeunload', warn)
  }, [dirty])
  const [mountAll, setMountAll] = useState(() => editActive || pendingScrollRestore() != null)
  useEffect(() => {
    if (mountAll) return
    const id = requestAnimationFrame(() => { startTransition(() => setMountAll(true)) })
    return () => cancelAnimationFrame(id)
  }, [mountAll])
  const railOf = (key: string) => (isRailKey(key) ? rails.find((r) => r.id === railIdOf(key)) : undefined)
  const labelOf = (key: string): string => {
    if (isRailKey(key)) return railOf(key)?.name ?? t`Custom rail`
    const def = registry[key]
    return def ? renderLabel(def.label) : key
  }
  const iconOf = (key: string): Icon | undefined => { const rail = railOf(key); return rail ? RAIL_ICONS[rail.spec.source] : registry[key]?.icon }
  const summaryOf = (key: string): ReactNode => {
    const own = summary?.(key)
    if (own) return own
    const rail = railOf(key)
    return rail ? renderLabel(RAIL_SOURCE_LABELS[rail.spec.source]) : null
  }
  const frameEls = () => Array.from(framesRef.current?.querySelectorAll<HTMLElement>('.layout-frame') ?? [])
  const partsOf = (el: HTMLElement) => ({
    body: el.querySelector<HTMLElement>(':scope > .layout-frame-body'), inner: el.querySelector<HTMLElement>(':scope > .layout-frame-body > .layout-frame-inner'),
  })
  const setLayout = (v: View, width: number) => {
    const c = framesRef.current
    if (!c) return
    c.style.setProperty('--el', String(v.e))
    c.style.setProperty('--e', String(v.e))
    c.style.setProperty('--sc', String(v.sc))
    c.style.setProperty('--w', String(width))
  }
  const restHeights = () => {
    const sc = view.current.sc
    const rows = frameEls() .map(partsOf) .filter((p): p is { body: HTMLElement; inner: HTMLElement } => p.body != null && p.inner != null)
    if (sc === 1) {
      for (const { body } of rows) { body.style.height = ''; body.removeAttribute('data-capped') }
      return
    }
    const heights = rows.map(({ inner }) => inner.offsetHeight * sc)
    rows.forEach(({ body }, i) => { body.style.height = `${Math.min(ROW_CAP, heights[i])}px`; body.toggleAttribute('data-capped', heights[i] > ROW_CAP + 1) })
  }
  const pickAnchor = () => {
    if (pageScrollTop() < 8) return null
    const refY = pageViewportHeight() * 0.4
    let el: HTMLElement | null = null
    let best = Infinity
    for (const f of frameEls()) {
      const r = f.getBoundingClientRect()
      const d = r.top <= refY && r.bottom >= refY ? 0 : Math.min(Math.abs(r.top - refY), Math.abs(r.bottom - refY))
      if (d < best) { best = d; el = f }
    }
    if (!el) return null
    const r = el.getBoundingClientRect()
    const y = clamp(refY, r.top, r.bottom)
    return { el, f: r.height ? (y - r.top) / r.height : 0, y }
  }
  const holdAnchor = (a: ReturnType<typeof pickAnchor>) => {
    if (!a) return
    const r = a.el.getBoundingClientRect()
    const d = r.top + a.f * r.height - a.y
    if (Math.abs(d) > 0.5) scrollPageTo(pageScrollTop() + d)
  }
  const held = useRef<Animation[]>([])
  const exitHold = useRef<{ el: HTMLElement; top: number } | null>(null)
  const release = () => {
    for (const a of held.current) a.cancel()
    held.current = []
  }
  const shrinkTo = (to: View, done?: () => void, push = 0) => {
    anim.current?.finish()
    release()
    const c = framesRef.current
    const from = view.current
    const frames = frameEls()
    const anchor = pickAnchor()
    const leadOf = (f: HTMLElement) =>
      f.dataset.ownHeading == null
        ? null
        : (partsOf(f).inner?.querySelector<HTMLElement>(
            ':scope > .section-header:first-child + *, :scope > :first-child > .section-header:first-child + *, :scope > :first-child:not(.section-header) + .section-header + *',
          ) ?? null)
    const headingOf = (f: HTMLElement) =>
      f.dataset.ownHeading == null
        ? null
        : (partsOf(f).inner?.querySelector<HTMLElement>(
            ':scope > .section-header:first-child, :scope > :first-child > .section-header:first-child, :scope > :first-child:not(.section-header) + .section-header',
          ) ?? null)
    const measure = (f: HTMLElement) => {
      const { body, inner } = partsOf(f)
      const fr = f.getBoundingClientRect()
      const r = body?.getBoundingClientRect()
      const lead = leadOf(f)?.getBoundingClientRect()
      return {
        top: fr.top, fh: fr.height, head: f.querySelector<HTMLElement>(':scope > .layout-frame-head')?.offsetHeight ?? 0, body, inner, bodyTop: r?.top ?? 0,
        left: r?.left ?? 0, w: r?.width ?? 0, h: r?.height ?? 0, capped: body?.hasAttribute('data-capped') ?? false, lead: lead && r ? lead.top - r.top : null,
      }
    }
    const before = frames.map(measure)
    const headings = frames.map((f) => { const el = to.e === 1 ? headingOf(f) : null; return el ? { el, r: el.getBoundingClientRect() } : null })
    if (c) { c.toggleAttribute('data-boxed', to.e === 1); c.toggleAttribute('data-trim', to.e === 1) }
    view.current = to
    setLayout(to, to.sc)
    restHeights()
    holdAnchor(anchor)
    const bar = barRef.current
    if (to.e === 0 && bar && c) {
      const first = c.querySelector('.layout-frame-inner')?.firstElementChild ?? c
      const withBar = first.getBoundingClientRect().top
      bar.style.display = 'none'
      barSpace.current = withBar - first.getBoundingClientRect().top
      bar.style.display = ''
    }
    const lift = to.e === 0 ? Math.max(0, barSpace.current - pageScrollTop()) : 0
    let settled = false
    const running: Animation[] = []
    const clones: HTMLElement[] = []
    const shrinking: HTMLElement[] = []
    const cleanup = () => {
      for (const n of clones) n.remove()
      for (const f of shrinking) delete f.dataset.shrinking
      if (c) delete c.dataset.animating
      anim.current = null
    }
    const settle = () => {
      if (settled) return
      settled = true
      if (to.e === 0) {
        held.current = running
        const refY = pageViewportHeight() * 0.4
        let best: { el: HTMLElement; top: number } | null = null
        let bestDist = Infinity
        for (const f of frameEls()) {
          const r = f.getBoundingClientRect()
          const dist = r.top <= refY && r.bottom >= refY ? 0 : Math.min(Math.abs(r.top - refY), Math.abs(r.bottom - refY))
          if (dist < bestDist) { bestDist = dist; best = { el: f, top: r.top } }
        }
        exitHold.current = best
      } else for (const a of running) a.cancel()
      cleanup()
      if (to.e !== 0) restHeights()
      done?.()
    }
    anim.current = {
      finish: settle,
      cancel: () => {
        settled = true
        for (const a of running) a.cancel()
        cleanup()
      },
    }
    if (reduceMotion || !c) { settle(); return }
    c.dataset.animating = 'true'
    const timing: KeyframeAnimationOptions = { duration: pacedMs(SHRINK_MS / 1000), easing: 'cubic-bezier(0.25, 1, 0.5, 1)', fill: to.e === 0 ? 'forwards' : 'none' }
    const clip = (w: number, h: number) => `polygon(0 0, ${w}px 0, ${w}px ${h}px, 0 ${h}px)`
    const after = frames.map(measure)
    const vh = pageViewportHeight()
    const near = (top: number, h: number) => top < vh * 1.5 && top + h > -vh * 0.5
    const starts: (() => void)[] = []
    const copies: { copy: HTMLElement; x: number; y: number; at: (typeof after)[number] }[] = []
    frames.forEach((f, i) => {
      const was = before[i]
      const now = after[i]
      if (!near(was.top - push, was.fh) && !near(now.top, now.fh)) return
      f.dataset.shrinking = 'true'
      shrinking.push(f)
      const { body, inner } = now
      const shift = was.lead != null && now.lead != null ? was.lead - (now.lead / to.sc) * from.sc : 0
      const heading = headings[i]
      if (heading && inner) {
        const copy = heading.el.cloneNode(true) as HTMLElement
        copy.setAttribute('aria-hidden', 'true')
        Object.assign(copy.style, { position: 'absolute', top: '0px', left: '0px', margin: '0', width: `${heading.r.width / from.sc}px`, pointerEvents: 'none' })
        heading.el.after(copy)
        clones.push(copy)
        copies.push({ copy, x: (heading.r.left - was.left) / from.sc, y: (heading.r.top - was.bodyTop - shift) / from.sc, at: now })
      }
      if (body && (was.capped || now.capped)) body.setAttribute('data-capped', '')
      if (to.e === 0 && body) body.style.height = `${now.h}px`
      starts.push(() => {
        const base = laid[i]
        const fromY = was.top - push - base
        const toY = now.top - base - lift
        if (Math.abs(fromY) > 0.5 || Math.abs(toY) > 0.5)
          running.push(f.animate([{ transform: `translateY(${fromY}px)` }, { transform: toY ? `translateY(${toY}px)` : 'none' }], timing))
        running.push(f.animate([{ opacity: from.e, bottom: `${now.fh - was.fh}px` }, { opacity: to.e, bottom: '0px' }], { ...timing, pseudoElement: '::before' }))
        const head = f.querySelector<HTMLElement>(':scope > .layout-frame-head')
        if (head)
          running.push(
            head.animate([{ opacity: from.e, transform: `translate(${was.left - now.left}px, ${(was.head - now.head) / 2}px)` }, { opacity: to.e, transform: 'none' }], timing),
          )
        if (!body || !inner) return
        const dx = was.left - now.left
        const bd = was.bodyTop - was.top - (now.bodyTop - now.top)
        running.push(body.animate([{ transform: `translate(${dx}px, ${bd}px)`, clipPath: clip(was.w, was.h) }, { transform: 'none', clipPath: clip(now.w, now.h) }], timing))
        if (was.capped || now.capped)
          running.push(
            body.animate(
              [{ opacity: was.capped ? 1 : 0, transform: `translateY(${was.h - now.h}px)` }, { opacity: now.capped ? 1 : 0, transform: 'none' }],
              { ...timing, pseudoElement: '::after' },
            ),
          )
        running.push(
          inner.animate(
            [{ transform: `translateY(${shift}px) scale(${from.sc})`, width: `${was.w / from.sc}px` }, { transform: `translateY(0) scale(${to.sc})`, width: `${now.w / to.sc}px` }],
            timing,
          ),
        )
      })
    })
    const laid = to.e === 0 ? frames.map((f) => f.getBoundingClientRect().top) : after.map((a) => a.top)
    const origins = copies.map(({ copy }) => copy.getBoundingClientRect())
    copies.forEach(({ copy, x, y, at }, k) => {
      const o = origins[k]
      copy.style.left = `${x - (o.left - at.left) / to.sc}px`
      copy.style.top = `${y - (o.top - at.bodyTop) / to.sc}px`
      starts.push(() => running.push(copy.animate([{ opacity: 1 }, { opacity: 0, offset: 0.55 }, { opacity: 0 }], timing)))
    })
    if (bar) starts.push(() => running.push(bar.animate([{ opacity: 1 - to.e }, { opacity: to.e }], timing)))
    for (const start of starts) start()
    void Promise.all(running.map((a) => a.finished)).then(settle, () => {})
  }
  const wasEditing = useRef(false)
  useLayoutEffect(() => {
    if (editActive && !wasEditing.current) {
      const bar = barRef.current
      const c = framesRef.current
      if (bar && c) {
        const first = c.querySelector('.layout-frame-inner')?.firstElementChild ?? c
        const withBar = first.getBoundingClientRect().top
        bar.style.display = 'none'
        barSpace.current = withBar - first.getBoundingClientRect().top
        bar.style.display = ''
      }
      const scrolled = pageScrollTop()
      if (scrolled > 0) scrollPageTo(scrolled + barSpace.current)
      leaving.current = false
      discardCreated.current = false
      setCreated(new Set())
      view.current = FULL
      setLayout(FULL, 1)
      restHeights()
      shrinkTo(EDIT, undefined, barSpace.current - (pageScrollTop() - scrolled))
    } else if (!editActive && wasEditing.current) {
      anim.current?.cancel()
      cancelFlipAnims()
      release()
      teardownDrag()
      setMoving(null)
      view.current = FULL
      setLayout(FULL, 1)
      framesRef.current?.removeAttribute('data-boxed')
      framesRef.current?.removeAttribute('data-trim')
      framesRef.current?.removeAttribute('inert')
      restHeights()
      const hold = exitHold.current
      exitHold.current = null
      if (hold && hold.el.isConnected) {
        const d = hold.el.getBoundingClientRect().top - hold.top
        if (Math.abs(d) > 0.5) scrollPageTo(pageScrollTop() + d)
      } else if (pageScrollTop() > 0) scrollPageTo(pageScrollTop() - barSpace.current)
      setSelected(null)
    }
    wasEditing.current = editActive
    // Runs when edit mode starts or ends.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [editActive])
  useLayoutEffect(
    () => {
      const pending = leaveDone.current
      if (pending) { leaveDone.current = null; pending() }
      return () => { anim.current?.cancel(); cancelFlipAnims(); release(); teardownDrag() }
    },
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [],
  )
  const leave = () => {
    if (leaving.current) return
    leaving.current = true
    setSelected(null)
    framesRef.current?.setAttribute('inert', '')
    const finish = () => {
      if (discardCreated.current) for (const id of created) deleteRail.mutate(id)
      onExit()
    }
    leaveDone.current = finish
    shrinkTo(FULL, () => { leaveDone.current = null; finish() })
  }
  useLayoutEffect(() => {
    if (!leaveAfterRender.current) return
    leaveAfterRender.current = false
    leave()
  })
  const observer = useRef<ResizeObserver | null>(null)
  useLayoutEffect(() => {
    observer.current ??= new ResizeObserver(() => { if (editRef.current && !anim.current && !dragRef.current) restHeights() })
    for (const el of frameEls()) {
      const { inner } = partsOf(el)
      if (inner) observer.current.observe(inner)
    }
    if (editRef.current && !anim.current && !dragRef.current) restHeights()
  })
  useEffect(() => () => observer.current?.disconnect(), [])
  const cancelFlipAnims = () => {
    for (const a of flipAnims.current) a.cancel()
    flipAnims.current = []
  }
  const captureFlip = (
    keep: string,
    { focus = false, highlight = false, reveal = false }: { focus?: boolean; highlight?: boolean; reveal?: boolean } = {},
  ) => {
    const els = frameEls()
    flip.current = {
      before: new Map(els.map((el) => [el.dataset.layoutKey ?? '', el.getBoundingClientRect().top])), keep, focus, highlight, reveal,
      addBefore: addBtnRef.current?.getBoundingClientRect().top ?? null,
    }
  }
  const toggleSection = (key: string, enabled: boolean) => { captureFlip(key, { reveal: enabled }); draft.update(key, { enabled }) }
  const updateSection = (key: string, patch: Partial<PageSection>) => {
    if ('enabled' in patch || 'hero' in patch || 'panels' in patch || 'options' in patch) { captureFlip(key, { reveal: patch.enabled === true }) }
    draft.update(key, patch)
  }
  const move = (from: number, to: number, animate = true) => {
    if (to < 0 || to >= sections.length || from === to) return
    if (animate) { const els = frameEls(); captureFlip(sections[from].key, { focus: els[from]?.contains(document.activeElement) ?? false, highlight: true }) }
    draft.move(from, to)
    const label = labelOf(sections[from].key)
    const position = to + 1
    const total = sections.length
    setAnnouncement(t`${label} moved to position ${position} of ${total}`)
  }
  const clearDragStyles = () => {
    const root = document.documentElement
    root.dataset.layoutNoAnim = ''
    for (const el of frameEls()) { el.style.transform = ''; el.style.transformOrigin = ''; el.classList.remove('is-lifted', 'is-dropping') }
    if (slotRef.current) slotRef.current.hidden = true
    delete root.dataset.layoutCarry
    void framesRef.current?.offsetHeight
    delete root.dataset.layoutNoAnim
  }
  useLayoutEffect(() => {
    if (clearAfterCommit.current) { clearAfterCommit.current = false; clearDragStyles(); restHeights(); runAfterDrop() }
    const f = flip.current
    if (!f) return
    flip.current = null
    cancelFlipAnims()
    const keep = frameEls().find((el) => el.dataset.layoutKey === f.keep)
    if (f.focus && keep && !keep.contains(document.activeElement)) keep.querySelector<HTMLElement>('.layout-frame-grip')?.focus({ preventScroll: true })
    const was = f.before.get(f.keep)
    if (keep && was != null) {
      const scrollDelta = keep.getBoundingClientRect().top - was
      if (Math.abs(scrollDelta) > 0.5) scrollPageTo(pageScrollTop() + scrollDelta)
    }
    if (reduceMotion) return
    const duration = pacedMs(0.28)
    const nextAnims: Animation[] = []
    for (const el of frameEls()) {
      const before = f.before.get(el.dataset.layoutKey ?? '')
      if (before == null) continue
      const d = before - el.getBoundingClientRect().top
      if (Math.abs(d) > 1) nextAnims.push(el.animate([{ transform: `translateY(${d}px)` }, { transform: 'none' }], { duration, easing: EASE_CSS }))
    }
    const addBtn = addBtnRef.current
    if (addBtn && f.addBefore != null) {
      const d = f.addBefore - addBtn.getBoundingClientRect().top
      if (Math.abs(d) > 1) nextAnims.push(addBtn.animate([{ transform: `translateY(${d}px)` }, { transform: 'none' }], { duration, easing: EASE_CSS }))
    }
    if (f.reveal && keep) {
      const body = partsOf(keep).body
      if (body) { nextAnims.push(body.animate([{ opacity: 0 }, { opacity: 1 }], { duration: pacedMs(DUR.medium), easing: EASE_CSS })) }
    }
    flipAnims.current = nextAnims
    if (f.highlight && keep) { keep.classList.add('is-moved'); window.setTimeout(() => keep.classList.remove('is-moved'), pacedMs(0.32)) }
    // Runs after the draft reorders.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [sections])
  const slotTops = (d: Pick<Drag, 'listTop' | 'others' | 'gap'>) => {
    const s = [d.listTop]
    for (const o of d.others) s.push(s[s.length - 1] + o.h + d.gap)
    return s
  }
  const applyShifts = (d: Drag) => {
    d.others.forEach((o, j) => {
      const top = d.s[j] + (j >= d.k ? d.me.h + d.gap : 0)
      const dy = Math.round(top - o.top)
      if (o.dy !== dy) { o.dy = dy; o.el.style.transform = dy ? `translate3d(0,${dy}px,0)` : '' }
    })
    if (slotRef.current) slotRef.current.style.transform = `translate3d(0,${d.s[d.k] - d.containerTop}px,0)`
    setMoving({ key: d.me.key, position: d.k + 1 })
  }
  const updateDrag = () => {
    const d = dragRef.current
    if (!d || d.dropping) return
    const top = clamp(d.py + pageScrollTop() - d.grabY, d.listTop - 28, d.listTop + d.total - d.me.h + 28)
    let best = 0
    let bestDist = Infinity
    d.s.forEach((slot, k) => {
      const dist = Math.abs(top - slot)
      if (dist < bestDist) { bestDist = dist; best = k }
    })
    if (best !== d.k && Math.abs(top - d.s[d.k]) - bestDist < 12) best = d.k
    if (best !== d.k) { d.k = best; applyShifts(d) }
    d.top = top
    const dx = clamp((d.px - d.startX) * 0.06, -10, 10)
    d.me.el.style.transform = `translate3d(${dx / LIFT}px,${(top - d.me.top) / LIFT}px,0)`
  }
  const dragTick = (time: number) => {
    const d = dragRef.current
    if (!d || d.dropping) return
    const dt = Math.min(48, time - d.last)
    d.last = time
    const topEdge = barBottom() + EDGE
    const bottomEdge = pageViewportHeight() - EDGE
    if (d.py >= topEdge || d.py < d.startY - 24) d.armTop = true
    if (d.py <= bottomEdge || d.py > d.startY + 24) d.armBottom = true
    let into = 0
    if (d.py < topEdge && d.armTop) into = -(topEdge - d.py) / EDGE
    else if (d.py > bottomEdge && d.armBottom) into = (d.py - bottomEdge) / EDGE
    if (into !== 0) {
      if (!d.edgeSince) d.edgeSince = time
      const p = Math.min(1, Math.abs(into))
      const speed = (240 + 1500 * p * p) * (1 + Math.min(1, (time - d.edgeSince) / 900) * 0.9)
      const next = clamp(pageScrollTop() + (Math.sign(into) * speed * dt) / 1000, 0, maxScroll())
      if (Math.abs(next - pageScrollTop()) >= 0.5) scrollPageTo(next)
    } else d.edgeSince = 0
    updateDrag()
    d.raf = requestAnimationFrame(dragTick)
  }
  const startDrag = (key: string, x: number, y: number, e: PointerEvent) => {
    setSelected(null)
    anim.current?.finish()
    const scroll = pageScrollTop()
    const slabs: Slab[] = frameEls().map((el) => {
      const r = el.getBoundingClientRect()
      return { el, key: el.dataset.layoutKey ?? '', top: r.top + scroll, h: r.height, left: r.left, dy: 0 }
    })
    const from = slabs.findIndex((s) => s.key === key)
    if (from < 0) return
    const me = slabs[from]
    const others = slabs.filter((_, i) => i !== from)
    const gap = slabs.length > 1 ? slabs[1].top - slabs[0].top - slabs[0].h : 0
    const containerTop = (framesRef.current?.getBoundingClientRect().top ?? 0) + scroll
    const d: Drag = {
      me, others, from, k: from, s: [], gap, listTop: slabs[0].top, containerTop,
      total: slabs.reduce((sum, s) => sum + s.h, 0) + gap * (slabs.length - 1), grabY: y + scroll - me.top, startX: x, startY: y, px: e.clientX,
      py: e.clientY, top: me.top, armTop: false, armBottom: false, last: performance.now(), edgeSince: 0, raf: 0, dropping: false,
    }
    d.s = slotTops(d)
    if (slotRef.current) { slotRef.current.style.height = `${me.h}px`; slotRef.current.hidden = false }
    me.el.style.transformOrigin = `${x - me.left}px ${d.grabY}px`
    me.el.classList.add('is-lifted')
    document.documentElement.dataset.layoutCarry = ''
    dragRef.current = d
    applyShifts(d)
    updateDrag()
    d.raf = requestAnimationFrame(dragTick)
  }
  const endDrag = (commit: boolean) => {
    const d = dragRef.current
    if (!d || d.dropping) return
    d.dropping = true
    cancelAnimationFrame(d.raf)
    if (!commit && d.k !== d.from) { d.k = d.from; applyShifts(d) }
    const dest = d.s[d.k]
    const duration = reduceMotion ? 0 : pacedMs(clamp(140 + Math.abs(d.top - dest) * 0.25, 160, 300) / 1000)
    const el = d.me.el
    el.style.setProperty('--drop', `${duration}ms`)
    el.classList.add('is-dropping')
    el.classList.remove('is-lifted')
    el.style.transform = `translate3d(0,${dest - d.me.top}px,0)`
    dragEndedAt.current = Date.now()
    dropTimer.current = window.setTimeout(
      () => {
        dragRef.current = null
        setMoving(null)
        dragEndedAt.current = Date.now()
        if (d.k !== d.from) { clearAfterCommit.current = true; move(d.from, d.k, false) } else { clearDragStyles(); restHeights(); runAfterDrop() }
      },
      Math.max(duration, 200) + 20,
    )
  }
  const teardownDrag = () => {
    dragStop.current?.()
    dragStop.current = null
    window.clearTimeout(dropTimer.current)
    afterDrop.current = null
    const d = dragRef.current
    if (d) cancelAnimationFrame(d.raf)
    if (d || document.documentElement.dataset.layoutCarry != null) { dragRef.current = null; clearDragStyles() }
  }
  const runAfterDrop = () => {
    const next = afterDrop.current
    afterDrop.current = null
    if (next === 'done') done()
    else if (next === 'cancel') cancel()
  }
  const press = (key: string, event: ReactPointerEvent) => {
    if (!editRef.current || anim.current || dragRef.current || leaving.current) return
    const startX = event.clientX
    const startY = event.clientY
    const id = event.pointerId
    let started = false
    const onMove = (e: PointerEvent) => {
      if (e.pointerId !== id) return
      if (!started) {
        if (Math.hypot(e.clientX - startX, e.clientY - startY) < DRAG_THRESHOLD) return
        started = true
        startDrag(key, startX, startY, e)
        return
      }
      e.preventDefault()
      const d = dragRef.current
      if (!d) return
      d.px = e.clientX
      d.py = e.clientY
      updateDrag()
    }
    const detach = () => {
      window.removeEventListener('pointermove', onMove)
      window.removeEventListener('pointerup', stop)
      window.removeEventListener('pointercancel', stop)
      dragStop.current = null
    }
    const stop = (e: PointerEvent) => {
      if (e.pointerId !== id) return
      detach()
      if (started) endDrag(e.type === 'pointerup')
    }
    window.addEventListener('pointermove', onMove, { passive: false })
    window.addEventListener('pointerup', stop)
    window.addEventListener('pointercancel', stop)
    dragStop.current = detach
  }
  useEffect(() => {
    if (!moving) return
    const off = onPageScroll(updateDrag)
    const onKey = (e: globalThis.KeyboardEvent) => { if (e.key === 'Escape') endDrag(false) }
    window.addEventListener('keydown', onKey)
    return () => { off(); window.removeEventListener('keydown', onKey) }
    // Bound for the length of one drag.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [moving != null])
  useEffect(() => {
    if (!pendingRail) return
    const key = `rail:${pendingRail.id}`
    const from = sections.findIndex((s) => s.key === key)
    if (from < 0) return
    setPendingRail(null)
    if (pendingRail.at != null && pendingRail.at !== from) draft.move(from, Math.min(pendingRail.at, sections.length - 1))
    setScrollKey(key)
  }, [pendingRail, sections, draft])
  useEffect(() => {
    if (!scrollKey) return
    document.querySelector(`[data-layout-key="${CSS.escape(scrollKey)}"]`)?.scrollIntoView({ block: 'nearest', behavior: reduceMotion ? 'auto' : 'smooth' })
    setScrollKey(null)
  }, [scrollKey, reduceMotion])
  const addDraft: CustomRailDraft = { placement, spec: { source: placement === 'home' ? 'library' : 'recommendations' } }
  const onRailCreated = (rail: CustomRail) => { setCreated((prev) => new Set(prev).add(rail.id)); setPendingRail({ id: rail.id, at: adding?.at ?? null }) }
  const waitForDrop = (then: 'done' | 'cancel') => {
    const d = dragRef.current
    if (!d) return false
    afterDrop.current = then
    if (!d.dropping) endDrag(then === 'done')
    return true
  }
  const done = () => {
    if (leaving.current || saving.current || waitForDrop('done')) return
    if (!dirty) { leave(); return }
    saving.current = true
    setSelected(null)
    save.mutate(
      { page, sections },
      {
        onSuccess: () => { okToast(now`Layout saved`); leave() }, onSettled: () => { saving.current = false },
      },
    )
  }
  useLayoutEffect(() => { if (!leaving.current) framesRef.current?.toggleAttribute('inert', save.isPending) }, [save.isPending])
  const cancel = () => {
    if (leaving.current || saving.current || waitForDrop('cancel')) return
    discardCreated.current = true
    if (!dirty) { leave(); return }
    leaveAfterRender.current = true
    draft.set(draft.baseline)
  }
  const selectedIndex = selected ? sections.findIndex((s) => s.key === selected.key) : -1
  const selectedSection = selectedIndex >= 0 ? sections[selectedIndex] : null
  const settingsFor = (section: PageSection, index: number, asSheet: boolean) => (
    <SectionSettings
      key={section.key} section={section} index={index} total={sections.length} def={registry[section.key]} rail={railOf(section.key)} panelHint={panelHint} optionHint={optionHint}
      sheet={asSheet} onChange={(patch) => updateSection(section.key, patch)} onMove={(to) => move(index, to)}
      onEditRail={() => { setSelected(null); setEditingRail(railOf(section.key) ?? null) }} onDeleteRail={() => { setSelected(null); setDeletingRail(railOf(section.key) ?? null) }}
    />
  )
  const movingLabel = moving ? labelOf(moving.key) : ''
  const movingPosition = moving?.position ?? 0
  const total = sections.length
  return (
    <>
      {editActive && (
        <div className="layout-edit-bar" ref={barRef}>
          <Group gap="sm" wrap="nowrap" style={{ minWidth: 0 }}>
            <IconLayoutDashboard size={18} />
            <div style={{ minWidth: 0 }}>
              <Text fw={600} size="sm"><Trans>Editing layout</Trans></Text>
              <Text size="xs" c="var(--ink-3)" truncate>
                {moving ? (
                  <Trans>
                    Moving {movingLabel}, {movingPosition} of {total}
                  </Trans>
                ) : (<Trans>Drag a section to move it. Select one to change it.</Trans>)}
              </Text>
            </div>
          </Group>
          <Group gap="xs" wrap="nowrap">
            {dirty && (<Text size="xs" c="var(--ink-3)" className="tnum" visibleFrom="sm"><Plural value={draft.changes} one="# change" other="# changes" /></Text>)}
            <Button variant="subtle" size="xs" leftSection={<IconPlus size={16} />} onClick={() => setAdding({ at: null })} disabled={save.isPending}><Trans>Add a rail</Trans></Button>
            <Button variant="default" size="xs" onClick={cancel} disabled={save.isPending}><Trans>Cancel</Trans></Button>
            <Button size="xs" onClick={done} loading={save.isPending}><Trans>Done</Trans></Button>
          </Group>
        </div>
      )}
      <div className="layout-frames" ref={framesRef} data-editing={editActive || undefined}>
        <div className="layout-drop-slot" ref={slotRef} hidden aria-hidden />
        {(() => {
          let shownEnabled = 0
          return sections.map((section, index) => {
            if (!editActive && section.enabled) {
              shownEnabled++
              if (!mountAll && shownEnabled > 2) return null
            }
            const blocked = unavailable?.(section.key)
            const rail = railOf(section.key)
            const open = selected?.key === section.key
            return (
              <Fragment key={section.key}>
                {editActive && index > 0 && <RailInserter onAdd={() => setAdding({ at: index })} />}
                <LayoutFrame
                  editing={editActive} section={section} index={index} total={sections.length} label={labelOf(section.key)} icon={iconOf(section.key)}
                  summary={summaryOf(section.key)} rail={rail} railLimit={railLimit} preview={preview} keepHeadings={registry[section.key]?.keepHeadings ?? false}
                  isNew={rail != null && created.has(rail.id)} unavailable={blocked ? renderLabel(blocked) : null} anchor={open && !sheet ? selected : null}
                  renderSettings={() => settingsFor(section, index, false)}
                  onOpen={(x, y, w, h) => {
                    if (Date.now() - dragEndedAt.current < 350) return
                    setSelected({ key: section.key, x, y, w, h })
                  }}
                  onClose={() => setSelected(null)} onToggle={() => toggleSection(section.key, !section.enabled)} onStep={(delta) => move(index, index + delta)}
                  onPress={(event) => press(section.key, event)}
                >
                  {render(section.key)}
                </LayoutFrame>
              </Fragment>
            )
          })
        })()}
      </div>
      {editActive && (
        <button ref={addBtnRef} type="button" className="layout-edit-add" onClick={() => setAdding({ at: null })} disabled={save.isPending}>
          <IconPlus size={16} />
          <Trans>Add a rail</Trans>
        </button>
      )}
      <VisuallyHidden aria-live="polite">{announcement}</VisuallyHidden>
      <Drawer
        opened={sheet && selectedSection != null} onClose={() => setSelected(null)} position="bottom" size="auto"
        title={selectedSection ? <ModalHeading title={labelOf(selectedSection.key)} /> : null} classNames={{ content: 'layout-settings-sheet' }}
        closeButtonProps={{ 'aria-label': t`Close` }} styles={{ content: { height: 'auto', maxHeight: '85dvh', flex: '0 0 auto' } }}
      >
        {sheet && selectedSection && settingsFor(selectedSection, selectedIndex, true)}
      </Drawer>
      {adding && <CustomRailEditor draft={addDraft} onSaved={onRailCreated} onClose={() => setAdding(null)} />}
      {editingRail && <CustomRailEditor rail={editingRail} onClose={() => setEditingRail(null)} />}
      <DeleteRailDialog
        opened={deletingRail != null} onClose={() => setDeletingRail(null)} railId={deletingRail?.id} railName={deletingRail?.name ?? ''}
        onDeleted={() => {
          const id = deletingRail?.id
          if (id != null) setCreated((prev) => new Set([...prev].filter((c) => c !== id)))
          setSelected(null)
        }}
      />
    </>
  )
}

function useCovers(
  key: string,
  rail: CustomRail | undefined,
  railLimit: number,
  preview: ((key: string) => (string | null)[]) | undefined,
): string[] {
  const { data: railItems } = useCustomRailItems(rail?.id ?? 0, railLimit, false)
  return (rail ? (railItems?.items ?? []).map((i) => i.thumbUrl ?? i.coverUrl) : (preview?.(key) ?? [])) .filter((u): u is string => !!u) .slice(0, 8)
}

function Covers({ urls }: { urls: string[] }) {
  if (urls.length === 0) return null
  return <span className="layout-covers" aria-hidden> {urls.map((src, i) => (<img key={i} src={src} alt="" loading="lazy" />))} </span>
}

function Badges({ section, isNew, unavailable }:  { section: PageSection; isNew?: boolean; unavailable?: string | null }) {
  const panelsOn = section.panels?.filter((p) => p.enabled).length
  const panelsTotal = section.panels?.length
  return (
    <>
      {!sectionVisible(section) && (<span className="layout-edit-badge"><Trans>Hidden</Trans></span>)}
      {section.hero && (<span className="layout-edit-badge" data-tone="brand"><Trans>Hero</Trans></span>)}
      {panelsTotal != null && panelsOn !== panelsTotal && (
        <span className="layout-edit-badge">
          <Trans>
            {panelsOn} of {panelsTotal} panels
          </Trans>
        </span>
      )}
      {unavailable && (<span className="layout-edit-badge" data-tone="warn"> {unavailable} </span>)}
      {isNew && (<span className="layout-edit-badge" data-tone="brand"><Trans>New</Trans></span>)}
    </>
  )
}

function LayoutFrame({
  editing,
  section,
  index,
  total,
  label,
  icon: SectionIcon,
  summary,
  rail,
  railLimit,
  preview,
  keepHeadings,
  isNew,
  unavailable,
  anchor,
  renderSettings,
  onOpen,
  onClose,
  onToggle,
  onStep,
  onPress,
  children,
}:  {
  editing: boolean; section: PageSection; index: number; total: number; label: string; icon: Icon | undefined; summary: ReactNode;
  rail: CustomRail | undefined; railLimit: number; preview: ((key: string) => (string | null)[]) | undefined; keepHeadings: boolean;
  isNew: boolean; unavailable: string | null; anchor: Selection | null; renderSettings: () => ReactNode;
  onOpen: (x: number, y: number, w?: number, h?: number) => void; onClose: () => void; onToggle: () => void;
  onStep: (delta: -1 | 1) => void; onPress: (event: ReactPointerEvent) => void; children: ReactNode;
}) {
  const { t } = useLingui()
  const ref = useRef<HTMLElement>(null)
  const settingsRef = useRef<HTMLButtonElement>(null)
  const titleId = useId()
  const visible = sectionVisible(section)
  const shownAnchor = useKeptValue(anchor)
  const covers = useCovers(section.key, rail, railLimit, visible ? undefined : preview)
  const openAt = (clientX: number, clientY: number) => {
    const box = ref.current?.getBoundingClientRect()
    if (!box) return
    onOpen(clientX - box.left, clientY - box.top)
  }
  const openFromButton = () => {
    const button = settingsRef.current?.getBoundingClientRect()
    const box = ref.current?.getBoundingClientRect()
    if (!button || !box) return
    onOpen(button.left - box.left, button.top - box.top, button.width, button.height)
  }
  const closeToButton = () => { onClose(); settingsRef.current?.focus({ preventScroll: true }) }
  const toggleFocus = useRef(false)
  const toggle = () => { toggleFocus.current = ref.current?.contains(document.activeElement) ?? false; onToggle() }
  useLayoutEffect(() => {
    if (!toggleFocus.current) return
    toggleFocus.current = false
    ref.current?.querySelector<HTMLElement>('[data-layout-toggle]')?.focus({ preventScroll: true })
  }, [visible])
  const onGripKey = (e: KeyboardEvent) => {
    if (e.key === 'ArrowUp' && index > 0) { e.preventDefault(); onStep(-1) } else if (e.key === 'ArrowDown' && index < total - 1) { e.preventDefault(); onStep(1) }
  }
  return (
    <section
      ref={ref} className="layout-frame" data-layout-key={section.key} data-hidden={!visible || undefined}
      data-selected={anchor != null || undefined} data-own-heading={!keepHeadings || undefined} aria-label={editing ? label : undefined}
      onPointerDown={(e) => {
        if (!editing || e.button !== 0 || !e.currentTarget.contains(e.target as Node)) return
        const target = e.target as HTMLElement
        const onGrip = target.closest('.layout-frame-grip') != null
        if (!onGrip && target.closest('button, a, input')) return
        if (e.pointerType !== 'mouse' && !onGrip) return
        if (e.pointerType === 'mouse') e.preventDefault()
        onPress(e)
      }}
      onClick={(e) => {
        if (!editing || !e.currentTarget.contains(e.target as Node)) return
        if ((e.target as HTMLElement).closest('button, a, input')) return
        openAt(e.clientX, e.clientY)
      }}
    >
      {editing && (
        <div className="layout-frame-head">
          <button type="button" className="layout-frame-grip" aria-label={t`Move ${label}`} aria-keyshortcuts="ArrowUp ArrowDown" onKeyDown={onGripKey}>
            <IconGripVertical size={16} />
          </button>
          {SectionIcon && (<span className="layout-frame-icon" aria-hidden> <SectionIcon size={16} /> </span>)}
          <span className="layout-frame-name">{label}</span>
          <Badges section={section} isNew={isNew} unavailable={unavailable} />
          {summary && <span className="layout-frame-summary">{summary}</span>}
          <span className="layout-frame-end">
            {!visible && <Covers urls={covers} />}
            {visible ? (
              <Tooltip label={t`Hide`}>
                <ActionIcon variant="subtle" color="var(--ink-2)" aria-label={t`Hide ${label}`} onClick={toggle} data-layout-toggle><IconEyeOff size={16} /></ActionIcon>
              </Tooltip>
            ) : (<Button size="xs" variant="default" leftSection={<IconEye size={16} />} onClick={toggle} aria-label={t`Show ${label}`} data-layout-toggle><Trans>Show</Trans></Button>)}
            <Tooltip label={t`Settings`}>
              <ActionIcon ref={settingsRef} variant="default" aria-label={t`Settings for ${label}`} aria-expanded={anchor != null} onClick={openFromButton}>
                <IconSettings size={16} />
              </ActionIcon>
            </Tooltip>
          </span>
        </div>
      )}
      {visible && (
        <div className="layout-frame-body" inert={editing}>
          <div className="layout-frame-inner" data-empty={t`Nothing to show right now`}><SectionErrorBoundary label={label}>{children}</SectionErrorBoundary></div>
        </div>
      )}
      <LazyOverlay open={anchor != null}>{(committed, onExited) => shownAnchor && (
        <Popover
          opened={committed && anchor != null} onExitTransitionEnd={onExited} onChange={(opened) => { if (!opened) onClose() }}
          closeOnEscape={false} position={shownAnchor.w != null ? 'bottom-end' : 'bottom-start'} offset={6} width={320} shadow="md"
          trapFocus withinPortal middlewares={{ flip: true, shift: { padding: 8 } }}
        >
          <Popover.Target>
            <span className="layout-frame-anchor" style={{ left: Math.max(0, shownAnchor.x), top: shownAnchor.y, width: shownAnchor.w, height: shownAnchor.h }} />
          </Popover.Target>
          <Popover.Dropdown
            p={6} aria-labelledby={titleId} className="layout-settings-pop"
            onKeyDown={(e) => {
              if (e.key !== 'Escape') return
              e.stopPropagation()
              closeToButton()
            }}
          >
            <div className="layout-settings-head">
              {SectionIcon && (<span className="layout-frame-icon" aria-hidden> <SectionIcon size={16} /> </span>)}
              <span id={titleId} className="layout-settings-title" tabIndex={-1} data-autofocus> {label} </span>
              <ActionIcon variant="subtle" color="var(--ink-2)" aria-label={t`Close`} onClick={closeToButton}><IconX size={16} /></ActionIcon>
            </div>
            {renderSettings()}
          </Popover.Dropdown>
        </Popover>
      )}</LazyOverlay>
    </section>
  )
}

function RailInserter({ onAdd }: { onAdd: () => void }) {
  return <div className="layout-insert"> <button type="button" className="layout-insert-button" onClick={onAdd}><IconPlus size={16} /><Trans>Add a rail here</Trans></button> </div>
}

export function LayoutEditLoading({ failed, onExit }: { failed?: boolean; onExit: () => void }) {
  if (failed) {
    return (
      <Group justify="center" py="xl" gap="sm">
        <Text size="sm" c="var(--ink-3)"><Trans>The layout could not be loaded.</Trans></Text>
        <Button variant="default" size="xs" onClick={onExit}><Trans>Exit editing</Trans></Button>
      </Group>
    )
  }
  return <DelayedLoader py={32} size="sm" />
}
