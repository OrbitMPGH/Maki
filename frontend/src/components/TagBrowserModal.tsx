import { Fragment, useCallback, useEffect, useMemo, useRef, useState, type ReactNode } from 'react'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { ActionIcon, Button, Checkbox, Skeleton, UnstyledButton } from '@mantine/core'
import { useDebouncedValue } from '@mantine/hooks'
import { SearchInput } from './ui/SearchInput'
import { Modal } from './ui/Modal'
import { DrillPanes } from './ui/DrillPanes'
import { IconArrowLeft, IconChevronRight, IconFolder, IconListTree, IconX } from '../lib/icons'
import { useRecommendationTags, type CatalogueTerm } from '../api/hooks'
import { buildTagTree, PATH_SEPARATOR, rankTagMatches, tagKey, type TagNode } from '../lib/tagTree'
import { useGenreOptions } from './CatalogueFilters'
import { formatNumber } from '../format'
import { ModalFooter, ModalHeading } from './ui/ModalShell'
import { MODAL_SIZE } from './ui/modalSizes'

const SEARCH_LIMIT = 100
const BROWSE_LIMIT = 300
// A trail starting with this is inside the Genres group rather than the tag tree.
const GENRES_KEY = '\u0000genres'

interface Row {
  id: string
  kind: 'genre' | 'tag'
  name: string
  label: string
  count?: number
  /** Ancestors, shown under the name in search results. */
  path?: string
  hasSubtags: boolean
  addable: boolean
  children: number
}

const termKey = (kind: string, name: string) => `${kind}:${name.toLowerCase()}`

const nodeRow = (node: TagNode): Row => ({
  id: node.key,
  kind: 'tag',
  name: node.name,
  label: node.name,
  count: node.count,
  path: node.path,
  hasSubtags: node.hasSubtags,
  addable: !node.synthetic,
  children: node.children.length,
})

const genreRow = (g: { value: string; label: string }): Row => ({
  id: `genre:${g.value}`,
  kind: 'genre',
  name: g.value,
  label: g.label,
  hasSubtags: false,
  addable: true,
  children: 0,
})

/**
 * Walks MangaBaka's tag tree and toggles terms in one picker's list. The list sits in a frame of
 * one height and each level slides in like a drill panel, so the window never resizes while the
 * path above the frame keeps every step one click away.
 */
export function TagBrowserModal({
  opened,
  onClose,
  kinds,
  tone,
  value,
  onChange,
}: {
  opened: boolean
  onClose: () => void
  kinds: ('genre' | 'tag')[]
  tone: 'include' | 'exclude'
  value: CatalogueTerm[]
  onChange: (terms: CatalogueTerm[]) => void
}) {
  const { t } = useLingui()
  const { data: tagOptions, isLoading } = useRecommendationTags()
  const genreOptions = useGenreOptions()
  const withGenres = kinds.includes('genre')

  const [search, setSearch] = useState('')
  const [trail, setTrail] = useState<string[]>([])
  const [withSubtags, setWithSubtags] = useState(false)
  const [reveal, setReveal] = useState<string | null>(null)
  const frameRef = useRef<HTMLDivElement>(null)
  const backRef = useRef<HTMLButtonElement>(null)
  // Where focus goes after a level change: the back button going in, the row's open button coming out.
  const focusAfter = useRef<string | null>(null)

  const tree = useMemo(() => buildTagTree(tagOptions ?? []), [tagOptions])
  const nodes = useMemo(() => {
    const map = new Map<string, TagNode>()
    const walk = (list: TagNode[]) => {
      for (const node of list) {
        map.set(node.key, node)
        walk(node.children)
      }
    }
    walk(tree)
    return map
  }, [tree])
  const keyByName = useMemo(() => {
    const map = new Map<string, string>()
    for (const option of tagOptions ?? []) map.set(option.name.toLowerCase(), tagKey(option))
    return map
  }, [tagOptions])

  const picked = useMemo(() => new Set(value.map((term) => termKey(term.kind, term.name))), [value])
  // Tree keys of the picked tags, for the "N picked" count on the groups that hold them.
  const pickedKeys = useMemo(
    () => value.flatMap((term) => (term.kind === 'tag' ? [keyByName.get(term.name.toLowerCase()) ?? ''] : [])),
    [value, keyByName],
  )
  const pickedInside = (row: Row) => {
    if (row.id === `genre:${GENRES_KEY}`) return value.filter((term) => term.kind === 'genre').length
    const prefix = row.id + PATH_SEPARATOR
    return pickedKeys.filter((key) => key.startsWith(prefix)).length
  }

  const needle = search.trim().toLowerCase()
  const [debouncedNeedle] = useDebouncedValue(needle, 100)
  const inGenres = trail[0] === GENRES_KEY
  const current = inGenres ? undefined : nodes.get(trail[trail.length - 1] ?? '')

  const searchRows = useCallback(
    (n: string): Row[] => {
      const genres = withGenres ? genreOptions.filter((g) => g.label.toLowerCase().includes(n)).map(genreRow) : []
      const tags = rankTagMatches(tagOptions ?? [], n, SEARCH_LIMIT).items.flatMap((option) => {
        const node = nodes.get(tagKey(option))
        return node ? [nodeRow(node)] : []
      })
      return [...genres, ...tags]
    },
    [withGenres, genreOptions, tagOptions, nodes],
  )

  const searching = needle !== '' && debouncedNeedle !== ''
  const results = useMemo(() => (searching ? searchRows(debouncedNeedle) : []), [searching, searchRows, debouncedNeedle])
  // Searching from inside a group lists that group's matches first.
  const scope = searching && current ? current.key + PATH_SEPARATOR : null
  const groupName = current?.name ?? ''
  const inScope = scope ? results.filter((row) => row.id.startsWith(scope)) : []
  const elsewhere = scope ? results.filter((row) => !row.id.startsWith(scope)) : results

  const levelRows = useMemo((): Row[] => {
    if (inGenres) return genreOptions.map(genreRow)
    return (current ? current.children : tree).map(nodeRow)
  }, [inGenres, genreOptions, current, tree])

  const isPicked = (row: Row) => picked.has(termKey(row.kind, row.name))

  const toggle = (row: Row) => {
    if (!row.addable) return
    const key = termKey(row.kind, row.name)
    if (picked.has(key)) {
      onChange(value.filter((term) => termKey(term.kind, term.name) !== key))
      return
    }
    const term: CatalogueTerm = { kind: row.kind, name: row.name }
    if (row.kind === 'tag' && withSubtags && row.hasSubtags) term.subtags = true
    onChange([...value, term])
  }

  const trailTo = (key: string) => {
    const segments = key.split(PATH_SEPARATOR)
    return segments.map((_, i) => segments.slice(0, i + 1).join(PATH_SEPARATOR))
  }
  const go = (next: string[], focus: string | null) => {
    focusAfter.current = focus
    setTrail(next)
    setSearch('')
  }
  const openRow = (row: Row) =>
    go(row.id === `genre:${GENRES_KEY}` ? [GENRES_KEY] : trailTo(row.id), 'back')
  const back = () => go(trail.slice(0, -1), trail[trail.length - 1] ?? null)
  const showInTree = (row: Row) => {
    setReveal(row.id)
    go(row.id.includes(PATH_SEPARATOR) ? trailTo(row.id).slice(0, -1) : [], null)
  }

  useEffect(() => {
    const target = focusAfter.current
    focusAfter.current = null
    if (target === 'back') backRef.current?.focus({ preventScroll: true })
    else if (target)
      frameRef.current
        ?.querySelector<HTMLElement>(`[data-open-key="${CSS.escape(target)}"]`)
        ?.focus({ preventScroll: true })
  }, [trail])
  useEffect(() => {
    if (!reveal) return
    const row = frameRef.current?.querySelector<HTMLElement>(`[data-row-key="${CSS.escape(reveal)}"]`)
    row?.scrollIntoView({ block: 'center' })
    const done = setTimeout(() => setReveal(null), 1600)
    return () => clearTimeout(done)
  }, [reveal, trail])

  const close = () => {
    setSearch('')
    onClose()
  }

  const noTags = !isLoading && (tagOptions?.length ?? 0) === 0
  const pageKey = searching ? `search:${trail.join('|')}` : `level:${trail.join('|')}`
  const rootLabel = withGenres ? t`Everything` : t`All tags`

  const crumbLabel = (key: string) => (key === GENRES_KEY ? t`Genres` : (nodes.get(key)?.name ?? key))
  // Every step stays a button; on a deep path the earlier ones shrink with an ellipsis instead.
  const crumbs: { label: string; depth: number }[] = [
    { label: rootLabel, depth: 0 },
    ...trail.map((key, i) => ({ label: crumbLabel(key), depth: i + 1 })),
  ]

  const row = (r: Row, opts: { showPath?: boolean; self?: boolean } = {}) => (
    <BrowseRow
      key={`${opts.self ? 'self:' : ''}${r.id}`}
      row={r}
      tone={tone}
      self={opts.self}
      showPath={opts.showPath}
      revealed={reveal === r.id}
      picked={isPicked(r)}
      inside={!opts.self && !opts.showPath && r.children > 0 ? pickedInside(r) : 0}
      onToggle={() => toggle(r)}
      onOpen={() => openRow(r)}
      onShowInTree={opts.showPath && r.kind === 'tag' ? () => showInTree(r) : undefined}
    />
  )

  let page: ReactNode
  if (isLoading) {
    page = [58, 40, 66, 48, 52].map((w) => (
      <div key={w} className="tag-browser-row" aria-hidden>
        <Skeleton h={16} w={16} />
        <Skeleton h={10} w={`${w}%`} my={12} />
      </div>
    ))
  } else if (searching) {
    page =
      results.length === 0 ? (
        <div className="tag-browser-empty">{t`No matches`}</div>
      ) : (
        <>
          {inScope.length > 0 && (
            <>
              <div className="tag-browser-section">{t`In ${groupName}`}</div>
              {inScope.map((r) => row(r, { showPath: true }))}
              {elsewhere.length > 0 && <div className="tag-browser-section">{t`Everywhere else`}</div>}
            </>
          )}
          {elsewhere.map((r) => row(r, { showPath: true }))}
        </>
      )
  } else if (trail.length === 0) {
    const groups = [
      ...(withGenres
        ? [{ ...genreRow({ value: GENRES_KEY, label: t`Genres` }), addable: false, children: genreOptions.length }]
        : []),
      ...levelRows.filter((r) => r.children > 0),
    ]
    // A tag at the root with nothing under it is picked, not opened.
    const loose = levelRows.filter((r) => r.children === 0)
    page =
      groups.length === 0 && loose.length === 0 && noTags ? (
        <div className="tag-browser-empty">{t`Tags appear once the recommendation index is built`}</div>
      ) : (
        <>
          <div className="tag-browser-grid">
            {groups.map((g) => (
              <GroupTile key={g.id} row={g} inside={pickedInside(g)} onOpen={() => openRow(g)} />
            ))}
          </div>
          {loose.map((r) => row(r))}
        </>
      )
  } else {
    const self = current && current.count != null ? nodeRow(current) : null
    page = (
      <>
        {self && row(self, { self: true })}
        {levelRows.slice(0, BROWSE_LIMIT).map((r) => row(r))}
        {levelRows.length > BROWSE_LIMIT && (
          <div className="tag-browser-empty">
            <Plural
              value={BROWSE_LIMIT}
              one="Showing the first # result. Search to narrow it down."
              other="Showing the first # results. Search to narrow it down."
            />
          </div>
        )}
      </>
    )
  }

  const levelCount =
    trail.length === 0 ? levelRows.filter((r) => r.children > 0).length + (withGenres ? 1 : 0) : levelRows.length
  const pickedTerms = value

  return (
    <Modal
      opened={opened}
      onClose={close}
      size={MODAL_SIZE.default}
      withinPortal
      // Opened from a filter popover (300), which can itself sit in a modal (up to 1000).
      zIndex={1010}
      title={<ModalHeading title={tone === 'include' ? t`Browse tags to include` : t`Browse tags to exclude`} />}
      closeButtonProps={{ 'aria-label': t`Close` }}
      // Every open Mantine modal closes on Escape from a window listener, so a browser opened from
      // another modal would close both. Marking focused elements opts them out; Escape is handled here.
      closeOnEscape={false}
      onFocus={(e) => e.target.setAttribute('data-mantine-stop-propagation', 'true')}
      onKeyDown={(e) => {
        if (e.key !== 'Escape' || e.nativeEvent.isComposing) return
        e.stopPropagation()
        close()
      }}
    >
      <div className="tag-browser" data-tone={tone}>
        <SearchInput
          data-autofocus
          placeholder={withGenres ? t`Search genres, tags or groups like Character Traits` : t`Search tags or groups like Character Traits`}
          value={search}
          onChange={(e) => setSearch(e.currentTarget.value)}
          onKeyDown={(e) => {
            if (e.key !== 'Enter' || !needle || e.nativeEvent.isComposing) return
            e.preventDefault()
            const rows = debouncedNeedle === needle ? [...inScope, ...elsewhere] : searchRows(needle)
            const first = rows.find((r) => r.addable && !isPicked(r))
            if (first) {
              toggle(first)
              setSearch('')
            }
          }}
          onClear={() => setSearch('')}
        />

        <Checkbox
          size="xs"
          label={t`Include subtags when adding`}
          checked={withSubtags}
          onChange={(e) => setWithSubtags(e.currentTarget.checked)}
        />

        <div className="tag-browser-trail">
          <ActionIcon
            ref={backRef}
            variant="subtle"
            color="var(--ink-2)"
            disabled={trail.length === 0 || searching}
            aria-label={t`Back`}
            onClick={back}
            className="tag-browser-back"
          >
            {trail.length === 0 || searching ? <IconListTree size={16} /> : <IconArrowLeft size={16} />}
          </ActionIcon>
          <nav className="tag-browser-crumbs" aria-label={t`Path`}>
            {searching ? (
              <span className="tag-browser-crumb" aria-current="page">
                <Plural value={results.length} one="# match" other="# matches" />
              </span>
            ) : (
              crumbs.map((c, i) => (
                <Fragment key={c.depth}>
                  {i > 0 && <span className="tag-browser-crumb-sep" aria-hidden>/</span>}
                  {c.depth === trail.length ? (
                    <span className="tag-browser-crumb" aria-current="page">
                      {c.label}
                    </span>
                  ) : (
                    <UnstyledButton
                      className="tag-browser-crumb"
                      data-link
                      onClick={() => go(trail.slice(0, c.depth), trail[c.depth] ?? null)}
                    >
                      {c.label}
                    </UnstyledButton>
                  )}
                </Fragment>
              ))
            )}
          </nav>
          {!searching && !isLoading && (
            <span className="tag-browser-trail-count">
              {trail.length === 0 ? (
                <Plural value={levelCount} one="# group" other="# groups" />
              ) : (
                <Plural value={levelCount} one="# tag" other="# tags" />
              )}
            </span>
          )}
        </div>

        <div className="tag-browser-frame" ref={frameRef}>
          <DrillPanes page={pageKey} depth={trail.length + (searching ? 0.5 : 0)} easeHeight={false}>
            <div className="tag-browser-page">{page}</div>
          </DrillPanes>
        </div>

        <ModalFooter
          status={
            pickedTerms.length > 0 ? (
              <div className="tag-browser-picks">
                <span className="tag-browser-picks-count">
                  <Plural value={pickedTerms.length} one="# selected" other="# selected" />
                </span>
                {pickedTerms.map((term) => {
                  const pickName = term.name
                  return (
                    <span key={termKey(term.kind, term.name)} className="tag-browser-pick" data-state={tone}>
                      <span className="tag-browser-pick-name">{pickName}</span>
                      <UnstyledButton
                        className="tag-browser-pick-remove"
                        aria-label={t`Remove ${pickName}`}
                        onClick={() => onChange(value.filter((v) => v !== term))}
                      >
                        <IconX size={12} />
                      </UnstyledButton>
                    </span>
                  )
                })}
              </div>
            ) : (
              <Plural value={0} one="# selected" other="# selected" />
            )
          }
        >
          <Button onClick={close}>
            <Trans>Done</Trans>
          </Button>
        </ModalFooter>
      </div>
    </Modal>
  )
}

/** A root group: a folder you open, with the picks inside it and how many tags it holds. */
function GroupTile({ row, inside, onOpen }: { row: Row; inside: number; onOpen: () => void }) {
  const { t } = useLingui()
  const { label } = row
  // Matches the trail key Back returns from, so focus lands back on this tile.
  const openKey = row.id === `genre:${GENRES_KEY}` ? GENRES_KEY : row.id
  return (
    <UnstyledButton className="tag-browser-tile" data-open-key={openKey} onClick={onOpen} aria-label={t`Open ${label}`}>
      <IconFolder size={16} className="tag-browser-folder" aria-hidden />
      <span className="tag-browser-tile-name">{row.label}</span>
      {inside > 0 && (
        <span className="tag-browser-inside">
          <Plural value={inside} one="# picked" other="# picked" />
        </span>
      )}
      <span className="tag-browser-tile-count">
        <Plural value={row.children} one="# tag" other="# tags" />
      </span>
      <IconChevronRight size={16} className="tag-browser-tile-chevron" aria-hidden />
    </UnstyledButton>
  )
}

function BrowseRow({
  row,
  tone,
  self,
  showPath,
  revealed,
  picked,
  inside,
  onToggle,
  onOpen,
  onShowInTree,
}: {
  row: Row
  tone: 'include' | 'exclude'
  /** The open group's own tag, listed first so it can be picked from inside. */
  self?: boolean
  showPath?: boolean
  revealed?: boolean
  picked: boolean
  /** How many picks sit somewhere under this row. */
  inside: number
  onToggle: () => void
  onOpen: () => void
  onShowInTree?: () => void
}) {
  const { t } = useLingui()
  const { label } = row
  const canOpen = row.children > 0 && !self
  const toggleLabel = picked ? t`Remove ${label}` : tone === 'include' ? t`Include ${label}` : t`Exclude ${label}`

  return (
    <div
      className="tag-browser-row"
      data-state={picked ? tone : undefined}
      data-self={self || undefined}
      data-revealed={revealed || undefined}
      data-row-key={row.id}
    >
      {row.addable ? (
        <Checkbox
          size="sm"
          color={tone === 'include' ? 'var(--ok)' : 'var(--danger-fill)'}
          iconColor={tone === 'include' ? 'var(--ok-on)' : undefined}
          checked={picked}
          onChange={onToggle}
          aria-label={toggleLabel}
        />
      ) : (
        <IconFolder size={16} className="tag-browser-folder tag-browser-spacer" aria-hidden />
      )}
      <UnstyledButton
        className="tag-browser-name"
        onClick={row.addable ? onToggle : onOpen}
      >
        <span className="tag-browser-label">
          <span className="tag-browser-label-name" data-group={!row.addable || undefined}>
            {label}
          </span>
          {showPath && row.path && <span className="tag-browser-label-path">{row.path}</span>}
        </span>
        {self && <span className="tag-browser-self">{t`This tag`}</span>}
        {inside > 0 && (
          <span className="tag-browser-inside">
            <Plural value={inside} one="# picked" other="# picked" />
          </span>
        )}
        {row.count != null && <span className="tag-browser-count">{formatNumber(row.count)}</span>}
      </UnstyledButton>
      {onShowInTree ? (
        <ActionIcon variant="subtle" color="var(--neutral)" onClick={onShowInTree} aria-label={t`Show ${label} in the tree`}>
          <IconListTree size={16} />
        </ActionIcon>
      ) : canOpen ? (
        <UnstyledButton className="tag-browser-open" data-open-key={row.id} onClick={onOpen} aria-label={t`Open ${label}`}>
          <span className="tag-browser-open-count">{formatNumber(row.children)}</span>
          <span className="tag-browser-open-word">
            <Plural value={row.children} one="subtag" other="subtags" />
          </span>
          <IconChevronRight size={16} aria-hidden />
        </UnstyledButton>
      ) : (
        // Holds the open button's column, so a leaf row's count lines up with its neighbours'.
        <span className="tag-browser-open-slot" aria-hidden />
      )}
    </div>
  )
}
