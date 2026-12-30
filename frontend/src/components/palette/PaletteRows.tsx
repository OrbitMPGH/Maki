import { Button, Loader } from '@mantine/core'
import { plural } from '@lingui/core/macro'
import { Trans, useLingui } from '@lingui/react/macro'
import { memo, useCallback, useEffect, useLayoutEffect, useMemo, useRef, type MouseEvent, type ReactNode } from 'react'
import { Link } from 'react-router-dom'
import { SERIES_TYPE_LABELS } from '../../api/readingProfiles'
import { useLabel } from '../../i18n-context'
import { useFollowedAdd } from '../../lib/followedAdds'
import { IconBooks, IconCheck, IconSearch, IconStar, type Icon } from '../../lib/icons'
import { serverChapterLabel } from '../../format'
import { useThemeChoice } from '../../theme-context'
import { MarkedText } from '../settings/MarkedText'
import { ProgressBar } from '../ui/ProgressBar'
import { SeriesLine } from '../ui/SeriesLine'
import { Thumb } from '../ui/Thumb'
import { optionId, type Part, type Place, type Row, type Section } from './rows'

export type PressPart = (row: Row, part: Part) => void

interface ListProps {
  rows: readonly Row[]
  at: Place
  listId: string
  /** What is typed, marked in names, and what the series' titles were found by. */
  typed: string
  marks: string
  /** The row that is doing something. */
  busy: string | null
  onChoose: (row: Row, part: Part) => void
  onPress: PressPart
}

/** What every way of pressing a part shares. Focus stays in the field: the choice is told by `aria-activedescendant`. */
function usePartProps({ at, listId, onPress }: Pick<ListProps, 'at' | 'listId' | 'onPress'>) {
  return (row: Row, index: number, part: Part, place: number, name?: string) => ({
    id: optionId(listId, { row: index, part: place }),
    role: 'option',
    tabIndex: -1,
    'aria-selected': index === at.row && place === at.part,
    'aria-label': name,
    'data-part': part.id,
    onMouseDown: (event: MouseEvent) => event.preventDefault(),
    onClick: (event: MouseEvent) => {
      event.stopPropagation()
      // The browser opens a link in another tab by itself.
      if ('to' in part.press && (event.ctrlKey || event.metaKey || event.shiftKey || event.altKey)) return
      event.preventDefault()
      onPress(row, part)
    },
  })
}

type PartProps = ReturnType<ReturnType<typeof usePartProps>>

/** The whole row as one thing to press: a link where it leads somewhere. */
function Whole({ part, props, className, children, ...rest }: {
  part: Part
  props: PartProps
  className: string
  children: ReactNode
  'data-active'?: boolean
}) {
  return 'to' in part.press ? (
    <Link {...rest} {...props} to={part.press.to} state={part.press.state} className={className}>
      {children}
    </Link>
  ) : (
    <button type="button" {...rest} {...props} className={className}>
      {children}
    </button>
  )
}

function PartButton({ part, props, main, chosen, loading }: {
  part: Part
  props: PartProps
  main: boolean
  chosen: boolean
  loading: boolean
}) {
  const shared = {
    ...props,
    size: 'xs',
    variant: main ? 'filled' : 'default',
    className: 'palette-part',
    'data-chosen': chosen || undefined,
    leftSection: part.icon && <part.icon size={16} />,
    loading,
  }
  return 'to' in part.press ? (
    <Button component={Link} to={part.press.to} state={part.press.state} {...shared}>
      {part.label}
    </Button>
  ) : (
    <Button {...shared}>{part.label}</Button>
  )
}

/** The whole row: the catalogue's facts are parted by lines only an eye sees, so its name is written out. */
function CatalogueRow({ row, marks, active, props }: {
  row: Extract<Row, { look: 'catalogue' }>
  marks: string
  active: boolean
  props: PartProps
}) {
  const { item, owned } = row
  const { t } = useLingui()
  const label = useLabel()
  const followed = useFollowedAdd(item.providerId)
  const type = item.type ? SERIES_TYPE_LABELS[item.type] : undefined
  const facts = [
    type && label(type),
    item.year,
    item.totalChapters != null && plural(item.totalChapters, { one: '# chapter', other: '# chapters' }),
  ]
  const state = owned || followed === 'ready' ? t`In your library` : followed ? t`On its way` : null
  return (
    <Whole
      part={row.parts[0]}
      props={{ ...props, 'aria-label': [item.title, ...facts, state].filter(Boolean).join(', ') }}
      className="command-palette-item"
      data-active={active}
    >
      <SeriesLine
        size="sm"
        link={false}
        title={<MarkedText text={item.title} query={marks} />}
        coverUrl={item.thumbUrl ?? item.coverUrl}
        meta={facts}
        keep={state}
      />
    </Whole>
  )
}

function Ground({ row }: { row: Extract<Row, { look: 'ground' }> }) {
  const { accent, accents } = useThemeChoice()
  const look = row.option.preview((accents.find((a) => a.id === accent) ?? accents[0]).swatch)
  return (
    <span className="palette-ground" style={{ background: look.ground }} aria-hidden>
      <span style={{ background: look.surface, borderColor: look.border }}>
        <i style={{ background: look.accent }} />
      </span>
    </span>
  )
}

function Text({ title, line }: { title: ReactNode; line?: ReactNode }) {
  return (
    <span className="palette-text">
      <span className="palette-title">{title}</span>
      {line && <span className="palette-line">{line}</span>}
    </span>
  )
}

const Lead = ({ icon: RowIcon, busy }: { icon: Icon; busy: boolean }) => (
  <span className="palette-icon">{busy ? <Loader size={18} /> : <RowIcon size={18} />}</span>
)

function Best({ row, index, marks, busy, part, chosen }: {
  row: Extract<Row, { look: 'best' }>
  index: number
  marks: string
  busy: boolean
  part: ReturnType<typeof usePartProps>
  chosen: number
}) {
  const { series, alt, line, parts } = row
  const said = [series.displayTitle, alt, line].filter(Boolean).join(', ')
  return (
    <>
      <Thumb src={series.coverUrl} size="lg" className="palette-best-cover" aria-hidden />
      <span className="palette-best-text">
        <span className="palette-best-title"><MarkedText text={series.displayTitle} query={marks} /></span>
        {alt && <span className="palette-line"><MarkedText text={alt} query={marks} /></span>}
        {line && <span className="palette-line">{line}</span>}
      </span>
      <span className="palette-parts">
        {parts.map((p, i) => (
          <PartButton
            key={p.id}
            part={p}
            // The first one also says what the row is: a screen reader hears only the chosen option.
            props={part(row, index, p, i, i === 0 ? `${p.label}, ${said}` : p.label)}
            main={i === 0}
            chosen={chosen === i}
            loading={busy && i === 0}
          />
        ))}
      </span>
    </>
  )
}

function Cover({ row, active, props }: { row: Extract<Row, { look: 'cover' }>; active: boolean; props: PartProps }) {
  const { item } = row
  const chapter = serverChapterLabel(item.chapterLabel)
  const part = row.parts[0]
  return (
    <span className="palette-cover-cell">
      <Whole part={part} props={props} className="palette-cover" data-active={active}>
        <Thumb src={item.coverUrl} size="lg" aria-hidden />
        <span className="palette-title">{item.seriesTitle}</span>
        <span className="palette-line">{chapter}</span>
        <ProgressBar kind="read" value={item.page > 0 ? item.page + 1 : 0} max={Math.max(1, item.pageCount)} size={3} />
        <span className="palette-line">{row.line.startsWith(`${chapter}, `) ? row.line.slice(chapter.length + 2) : row.line}</span>
      </Whole>
    </span>
  )
}

/** The tint of the chosen row, which moves to the next one. */
function useTint(rows: readonly Row[], at: Place) {
  const wrap = useRef<HTMLDivElement>(null)
  const tint = useRef<HTMLDivElement>(null)
  const shown = useRef<readonly Row[] | null>(null)
  const place = useCallback((move: boolean) => {
    const bar = tint.current
    const active = wrap.current?.querySelector<HTMLElement>('.command-palette-item[data-active="true"]')
    if (!bar || !wrap.current) return
    if (!active || active.offsetHeight === 0) {
      bar.style.opacity = '0'
      delete wrap.current.dataset.highlightReady
      return
    }
    let top = 0
    for (let el: HTMLElement | null = active; el && el !== wrap.current; el = el.offsetParent as HTMLElement | null) top += el.offsetTop
    // From nowhere, or in another list, it is simply there.
    if (move && bar.style.opacity === '1') bar.dataset.animated = ''
    else delete bar.dataset.animated
    bar.style.transform = `translate3d(0, ${top}px, 0)`
    bar.style.height = `${active.offsetHeight}px`
    bar.style.opacity = '1'
    wrap.current.dataset.highlightReady = ''
  }, [])
  useLayoutEffect(() => {
    place(shown.current === rows)
    shown.current = rows
  }, [rows, at.row, place])
  useEffect(() => {
    const el = wrap.current
    if (!el) return
    const observer = new ResizeObserver(() => place(false))
    observer.observe(el)
    return () => observer.disconnect()
  }, [place])
  return { wrap, tint }
}

/** Memoised, so that a typed letter does not wait for the rows of the previous one to render again. */
export const PaletteRows = memo(function PaletteRows(list: ListProps) {
  const { rows, at, typed, marks, busy, onChoose, onPress } = list
  const { t } = useLingui()
  const label = useLabel()
  const { wrap, tint } = useTint(rows, at)
  const partProps = usePartProps(list)
  const pointer = useRef<{ x: number; y: number } | null>(null)

  const headings: Record<Exclude<Section, null>, string> = {
    reading: t`Continue reading`,
    do: t({ message: 'Do', context: 'heading over things the search window can do' }),
    pages: t`Pages`,
    catalogue: t`In the catalogue`,
  }
  const sections = useMemo(() => {
    const all: { section: Section; from: number; rows: Row[] }[] = []
    rows.forEach((row, i) => {
      const last = all.at(-1)
      if (last && last.section === row.section) last.rows.push(row)
      else all.push({ section: row.section, from: i, rows: [row] })
    })
    return all
  }, [rows])

  /** A row that moves under a pointer that doesn't isn't pointed at. */
  const onMouseMove = (event: MouseEvent) => {
    const { clientX: x, clientY: y } = event
    const before = pointer.current
    pointer.current = { x, y }
    if (before ? before.x === x && before.y === y : event.movementX === 0 && event.movementY === 0) return
    const target = event.target as Element
    const row = rows[Number(target.closest('[data-row]')?.getAttribute('data-row') ?? -1)]
    if (!row) return
    const id = target.closest('[data-part]')?.getAttribute('data-part')
    onChoose(row, row.parts.find((part) => part.id === id) ?? row.parts[0])
  }

  const content = (row: Row) => {
    const working = busy === row.key
    switch (row.look) {
      case 'series':
        return (
          <SeriesLine
            size="sm"
            link={false}
            seriesId={row.series.id}
            title={<MarkedText text={row.series.displayTitle} query={marks} />}
            coverUrl={row.series.coverUrl}
            visual={row.series.coverUrl ? undefined : <IconBooks size={18} />}
            meta={[row.alt && <span key="alt"><MarkedText text={row.alt} query={marks} /></span>]}
            keep={row.line}
          />
        )
      case 'line':
      case 'action':
        return (
          <>
            <Lead icon={row.icon} busy={working} />
            <Text
              title={row.look === 'line' && !row.plain ? <MarkedText text={row.title} query={typed} /> : row.title}
              line={row.line}
            />
          </>
        )
      case 'waiting':
        return (
          <span className="palette-waiting">
            <Lead icon={IconSearch} busy={false} />
            <Trans>Searching the catalogue</Trans>
          </span>
        )
      case 'score':
        return (
          <>
            <Lead icon={IconStar} busy={working} />
            <span className="palette-score">{row.score}</span>
            <Text title={row.word} />
            {row.now && <span className="palette-now"><IconCheck size={16} /><Trans>Your rating</Trans></span>}
          </>
        )
      case 'ground':
        return (
          <>
            <Ground row={row} />
            <Text title={label(row.option.label)} />
            {row.now && <span className="palette-now"><IconCheck size={16} /><Trans>Now</Trans></span>}
          </>
        )
      default:
        return null
    }
  }

  const draw = (row: Row, index: number) => {
    const active = index === at.row
    if (row.look === 'cover') {
      const name = `${row.item.seriesTitle}, ${row.line}`
      return (
        <span key={row.key} data-row={index} role="presentation">
          <Cover row={row} active={active} props={partProps(row, index, row.parts[0], 0, name)} />
        </span>
      )
    }
    if (row.look === 'catalogue') {
      return (
        <div key={row.key} data-row={index} role="presentation">
          <CatalogueRow row={row} marks={marks} active={active} props={partProps(row, index, row.parts[0], 0)} />
        </div>
      )
    }
    if (row.parts.length === 1) {
      return (
        <div key={row.key} data-row={index} role="presentation">
          <Whole
            part={row.parts[0]}
            props={partProps(row, index, row.parts[0], 0)}
            className="command-palette-item"
            data-active={active}
          >
            {content(row)}
          </Whole>
        </div>
      )
    }
    const name = row.look === 'best' ? row.series.displayTitle : row.look === 'action' ? row.title : undefined
    return (
      <div
        key={row.key}
        data-row={index}
        data-active={active}
        data-look={row.look}
        role="group"
        aria-label={name}
        className="command-palette-item"
        onMouseDown={(event) => event.preventDefault()}
        onClick={() => onPress(row, row.parts[0])}
      >
        {row.look === 'best' ? (
          <Best
            row={row}
            index={index}
            marks={marks}
            busy={busy === row.key}
            part={partProps}
            chosen={active ? at.part : -1}
          />
        ) : (
          <>
            {content(row)}
            <span className="palette-parts">
              {row.parts.map((part, i) => (
                <PartButton
                  key={part.id}
                  part={part}
                  props={partProps(row, index, part, i, i === 0 ? `${name}, ${part.label}` : part.label)}
                  main={false}
                  chosen={active && at.part === i}
                  loading={false}
                />
              ))}
            </span>
          </>
        )}
      </div>
    )
  }

  return (
    <div ref={wrap} className="command-palette-rows-wrap" onMouseMove={onMouseMove}>
      <div ref={tint} className="command-palette-highlight" aria-hidden />
      {sections.map(({ section, from, rows: own }) => {
        const drawn = own.map((row, i) => draw(row, from + i))
        if (section === null) return <div key={`rows-${from}`} role="presentation">{drawn}</div>
        return (
          <div key={section} role="group" aria-label={headings[section]}>
            <div className="palette-heading" aria-hidden>{headings[section]}</div>
            {section === 'reading' ? <div className="palette-covers">{drawn}</div> : drawn}
          </div>
        )
      })}
    </div>
  )
})
