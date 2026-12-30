import { ActionIcon, ScrollArea, Skeleton } from '@mantine/core'
import { useLingui as useLinguiRender } from '@lingui/react'
import { Trans, useLingui } from '@lingui/react/macro'
import { useDeferredValue, useEffect, useId, useLayoutEffect, useMemo, useRef, useState } from 'react'
import type { RecommendationItem } from '../../api/hooks'
import { useRatingFormat } from '../../api/ratings'
import { useLabel } from '../../i18n-context'
import { IconArrowLeft } from '../../lib/icons'
import { preloadRoute } from '../../lib/routePreload'
import { useStableActions } from '../../lib/useStableActions'
import { warmChapter } from '../../lib/warmChapter'
import { WARM_DELAY_MS } from '../../lib/warmRead'
import type { NavItem } from '../../nav'
import { useThemeChoice } from '../../theme-context'
import { warmDiscoverDetailModal } from '../discover/discoverDetailModalChunk'
import { EmptyState } from '../ui/EmptyState'
import { ListError, SkeletonRows } from '../ui/ListState'
import { Note } from '../ui/Note'
import { SearchInput } from '../ui/SearchInput'
import type { ActionDone, PaletteAction } from './paletteActions'
import { PaletteFoot } from './PaletteFoot'
import { PaletteRows } from './PaletteRows'
import type { Waiting } from './placeRows'
import { moved, optionId, type MoveKey, type Part, type Place, type Press, type Row } from './rows'
import { backgroundRows, rateRows } from './steps'
import type { Doer } from './useDoer'
import { useRows } from './useRows'

export interface PaletteBodyProps {
  navItems: readonly NavItem[]
  waiting: Waiting
  /** False while it fades out: its rows are still there to be picked a second time. */
  opened: boolean
  startWith: string
  phone: boolean
  doer: Doer
  busy: string | null
  failure: string | null
  work: (key: string, run: () => Promise<ActionDone | void>) => void
  forgetFailure: () => void
  go: (press: Extract<Press, { to: string }>) => void
  openTitle: (item: RecommendationItem) => void
  onClose: () => void
}

type Step = { kind: 'rate'; seriesId: number } | { kind: 'background'; before: string }

/** The chosen row, remembered by what it is. `index` is where it stood, for when it goes away. */
interface Choice {
  scope: string
  key: string
  part: string
  index: number
}

interface Typed extends MoveKey {
  ctrl?: boolean
}

const pathOf = (path: string) => new URL(path, window.location.origin).pathname

/** Loads the first pages of the chosen row's chapter once the choice has rested on it. */
function useWarmChoice(chapterId: number | undefined) {
  const cancel = useRef<() => void>(undefined)
  useEffect(() => {
    // Only a move to another row stops what was started: the row that was pressed goes away as well.
    cancel.current?.()
    cancel.current = undefined
    if (chapterId === undefined) return
    const timer = setTimeout(() => {
      cancel.current = warmChapter(chapterId)
    }, WARM_DELAY_MS)
    return () => clearTimeout(timer)
  }, [chapterId])
}

/** The field, the list and the keys. It lives as long as the window is open, so it always starts anew. */
export function PaletteBody({
  navItems, waiting, opened, startWith, phone, doer, busy, failure, work, forgetFailure, go, openTitle, onClose,
}: PaletteBodyProps) {
  const { t } = useLingui()
  const { i18n } = useLinguiRender()
  const label = useLabel()
  const { precision } = useRatingFormat()
  const { background, setBackground, backgrounds } = useThemeChoice()
  const [text, setText] = useState(startWith)
  // The letter shows first, the results for it right after.
  const searched = useDeferredValue(text)
  const typed = searched.trim()
  const [step, setStep] = useState<Step | null>(null)
  const [side, setSide] = useState<1 | -1 | 0>(0)
  const [choiceMade, setChoice] = useState<Choice | null>(null)
  /** What was typed and chosen before the step was opened. */
  const before = useRef<{ text: string; choice: Choice | null }>({ text: '', choice: null })
  /** A background was chosen, so leaving the step doesn't put the old one back. */
  const keeps = useRef(false)
  /** Keys pressed before the rows they were meant for were there. */
  const early = useRef<Typed[]>([])
  const keyboardMoved = useRef(false)
  const inputRef = useRef<HTMLInputElement>(null)
  const listRef = useRef<HTMLDivElement>(null)
  const listId = useId()

  const hands = useStableActions({
    start: (key: string, action: PaletteAction, picked?: string) => {
      const next = action.step
      if (!next) {
        if (action.run) work(key, () => action.run!(picked))
        return
      }
      before.current = { text, choice: choiceMade }
      keeps.current = false
      setStep(next.kind === 'rate' ? next : { kind: 'background', before: background })
      setSide(1)
      setText('')
      inputRef.current?.focus()
    },
    wait: () => {
      early.current = [{ key: 'Enter' }]
    },
    rate: (value: number) => {
      const series = step?.kind === 'rate' ? list.library?.find((s) => s.id === step.seriesId) : undefined
      if (series) work(`score-${value}`, () => doer.rate(series, value))
    },
    chooseBackground: (id: string) => {
      if (step?.kind !== 'background') return
      const old = step.before
      const option = backgrounds.find((b) => b.id === id)
      keeps.current = true
      setBackground(id)
      if (id === old || !option) return onClose()
      work(`ground-${id}`, async () => ({
        name: label(option.label),
        did: t`Background changed`,
        undo: () => setBackground(old),
      }))
    },
  })
  const { start, wait, rate, chooseBackground } = hands

  const list = useRows(
    step ? '' : typed,
    navItems,
    waiting,
    useMemo(() => ({ doer, go, work, start, openTitle, wait }), [doer, go, work, start, openTitle, wait]),
  )
  const rated = step?.kind === 'rate' ? list.library?.find((s) => s.id === step.seriesId) : undefined
  const stepRows = useMemo(() => {
    if (!step) return null
    const render = i18n._.bind(i18n)
    if (step.kind === 'background') return backgroundRows(backgrounds, step.before, typed, render, chooseBackground)
    return rated ? rateRows(rated, typed, precision, render, rate) : []
  }, [step, typed, i18n, i18n.locale, backgrounds, rated, precision, chooseBackground, rate])
  const rows = stepRows ?? list.rows
  const unsettled = !step && list.unsettled

  const scope = `${step?.kind ?? ''}:${typed}`
  let choice = choiceMade?.scope === scope ? choiceMade : null
  if (!choice && !unsettled && rows.length > 0) {
    // Kept from the first list for these words, so that whatever arrives later doesn't take its place.
    const index = Math.max(0, rows.findIndex((row) => 'now' in row && row.now))
    choice = { scope, key: rows[index].key, part: rows[index].parts[0].id, index }
    setChoice(choice)
  }
  const found = choice ? rows.findIndex((row) => row.key === choice.key) : -1
  const row = choice ? (found >= 0 ? found : Math.min(choice.index, rows.length - 1)) : -1
  const part = Math.max(0, rows[row]?.parts.findIndex((p) => p.id === choice?.part) ?? 0)
  const at = useMemo((): Place => ({ row, part }), [row, part])
  const chosen: Row | undefined = rows[row]

  const choose = (to: Row, toPart: Part) => {
    if (choice?.key === to.key && choice.part === toPart.id) return
    setChoice({ scope, key: to.key, part: toPart.id, index: rows.indexOf(to) })
  }
  const press = (what: Press) => {
    if ('to' in what) go(what)
    else what.act()
  }
  const pick = useStableActions({
    choose,
    press: (from: Row, own: Part) => {
      if (!opened) return
      choose(from, own)
      press(own.press)
    },
  })

  const type = (next: string) => {
    early.current = []
    forgetFailure()
    setText(next)
  }
  const back = () => {
    if (!step) return
    early.current = []
    forgetFailure()
    setStep(null)
    setSide(-1)
    setText(before.current.text)
    setChoice(before.current.choice)
    inputRef.current?.focus()
  }

  const follow = (keys: Typed[]) => {
    let place = at
    for (const [i, key] of keys.entries()) {
      if (key.key === 'Enter') {
        const own = rows[place.row]
        // Nothing is known yet: the key waits for it, and does what the row then does.
        if (!own || own.look === 'waiting') {
          early.current = own || unsettled ? keys.slice(i) : []
          break
        }
        press((key.ctrl && own.ctrl) || own.parts[place.part].press)
        return
      }
      place = moved(rows, place, key, { rtl: document.dir === 'rtl', empty: text === '' }) ?? place
    }
    const own = rows[place.row]
    if (!own || (place.row === at.row && place.part === at.part)) return
    keyboardMoved.current = true
    choose(own, own.parts[place.part])
  }
  // A layout effect, or a key pressed right after those rows came would go first.
  useLayoutEffect(() => {
    if (opened && searched === text && early.current.length > 0) follow(early.current.splice(0))
  })

  function onKeyDown(e: React.KeyboardEvent) {
    if (!opened) return
    // An IME uses Enter and the arrows to pick and commit a candidate (Safari reports keyCode 229).
    if (e.nativeEvent.isComposing || e.keyCode === 229) return
    if (e.key === 'Backspace' && text === '' && step) {
      e.preventDefault()
      back()
      return
    }
    const key: Typed = { key: e.key, shift: e.shiftKey, ctrl: e.ctrlKey || e.metaKey }
    const settled = searched === text
    if (e.key === 'Enter' || e.key === 'ArrowDown' || e.key === 'ArrowUp') {
      e.preventDefault()
    } else if (e.key === 'Tab' || e.key === 'ArrowLeft' || e.key === 'ArrowRight') {
      // Past the last button Tab goes on as it does anywhere, and Left and Right stay with the text.
      if (!settled || !moved(rows, at, key, { rtl: document.dir === 'rtl', empty: text === '' })) return
      e.preventDefault()
    } else return
    if (settled) follow([key])
    else early.current.push(key)
  }

  const escape = useStableActions({ press: () => (step ? back() : onClose()) })
  useEffect(() => {
    if (!opened) return
    const onEscape = (event: KeyboardEvent) => {
      if (event.key !== 'Escape' || event.isComposing || event.keyCode === 229) return
      event.preventDefault()
      event.stopPropagation()
      escape.press()
    }
    window.addEventListener('keydown', onEscape, { capture: true })
    return () => window.removeEventListener('keydown', onEscape, { capture: true })
  }, [opened, escape])

  // The background of the chosen row is there to be looked at. Leaving without choosing puts the old one back.
  const shownGround = step?.kind === 'background' && chosen?.look === 'ground' ? chosen.option.id : null
  useEffect(() => {
    if (opened && shownGround) setBackground(shownGround)
  }, [opened, shownGround, setBackground])
  useEffect(() => {
    if (step?.kind !== 'background' || !opened) return
    return () => {
      if (!keeps.current) setBackground(step.before)
    }
  }, [step, opened, setBackground])

  useLayoutEffect(() => {
    if (listRef.current) listRef.current.scrollTop = 0
  }, [scope])
  // Only a key scrolls: a row under the pointer is on screen already.
  useEffect(() => {
    if (!keyboardMoved.current) return
    keyboardMoved.current = false
    if (at.row === 0 && listRef.current) listRef.current.scrollTop = 0
    listRef.current?.querySelector('[data-active="true"]')?.scrollIntoView({ block: 'nearest', inline: 'nearest' })
  }, [at])

  useWarmChoice(opened ? chosen?.reads : undefined)
  // The chosen page's code loads ahead, so picking it lands with its page transition.
  const chosenPress = chosen?.parts[part]?.press
  const chosenPath = opened && chosenPress && 'to' in chosenPress ? chosenPress.to : undefined
  useEffect(() => {
    if (chosenPath) preloadRoute(pathOf(chosenPath))
  }, [chosenPath])
  const catalogue = rows.some((r) => r.look === 'catalogue')
  useEffect(() => {
    if (catalogue) warmDiscoverDetailModal()
  }, [catalogue])

  const ratedTitle = rated?.displayTitle ?? ''
  const stepTitle = !step ? null : step.kind === 'rate' ? t`Rate ${ratedTitle}` : t`Background`
  const phase = step ? 'ready' : list.seriesPhase

  const drawn = useMemo(
    () => (
      <PaletteRows
        rows={rows}
        at={at}
        listId={listId}
        typed={typed}
        marks={list.marks}
        busy={busy}
        onChoose={pick.choose}
        onPress={pick.press}
      />
    ),
    [rows, at, listId, typed, list.marks, busy, pick],
  )

  return (
    <div className="palette">
      <SearchInput
        ref={inputRef}
        aria-label={stepTitle ?? t`Read, find or do anything`}
        autoFocus
        data-autofocus
        value={text}
        onChange={(e) => type(e.currentTarget.value)}
        onClear={() => {
          type('')
          inputRef.current?.focus()
        }}
        onKeyDown={onKeyDown}
        placeholder={step ? t`Type to narrow the list` : t`Read, find or do anything`}
        role="combobox"
        aria-expanded
        aria-controls={listId}
        aria-autocomplete="list"
        spellCheck={false}
        aria-activedescendant={chosen ? optionId(listId, at) : undefined}
        variant="unstyled"
        size="lg"
        className="command-palette-field"
        ps="md"
        pe={phone ? 56 : 'md'}
        py={4}
      />
      {failure && (
        <div className="palette-note">
          <Note tone="danger" role="alert">{failure}</Note>
        </div>
      )}
      <ScrollArea type="auto" scrollbars="y" viewportRef={listRef} className="command-palette-list">
        <div
          key={step?.kind ?? 'list'}
          className={side ? 'mv-step' : undefined}
          style={{ '--side': side } as React.CSSProperties}
        >
          {step && (
            <div className="palette-step">
              <ActionIcon
                variant="subtle"
                color="var(--neutral)"
                size="md"
                aria-label={t`Back`}
                onMouseDown={(e) => e.preventDefault()}
                onClick={back}
              >
                <IconArrowLeft size={18} />
              </ActionIcon>
              <span>{stepTitle}</span>
            </div>
          )}
          {!step && !typed && unsettled && (
            <div className="palette-loading" aria-busy>
              {Array.from({ length: 5 }, (_, i) => (
                <Skeleton key={i} radius="sm" className="delayed-fallback" />
              ))}
            </div>
          )}
          {rows.length === 0 && phase !== 'pending' && phase !== 'error' && (
            <EmptyState compact mood="asking" title={t`No matches`} />
          )}
          <div id={listId} role={rows.length > 0 ? 'listbox' : undefined} aria-label={stepTitle ?? t`Results`}>
            {drawn}
          </div>
          {/* Series are the one part of the list that waits on the server; pages and settings are local. */}
          {typed && phase === 'pending' && (
            <div className="palette-note delayed-fallback" aria-busy>
              <SkeletonRows rows={2} height={44} gap={2} />
            </div>
          )}
          {typed && phase === 'offline' && (
            <div className="palette-note">
              <Note>
                <Trans>Your library can't be searched offline.</Trans>
              </Note>
            </div>
          )}
          {typed && phase === 'error' && (
            <div className="palette-note">
              <ListError
                title={t`Couldn't search your library`}
                error={list.seriesQuery.error}
                onRetry={list.seriesQuery.refetch}
              />
            </div>
          )}
        </div>
      </ScrollArea>
      {!phone && <PaletteFoot row={chosen} part={part} step={step !== null} />}
    </div>
  )
}
