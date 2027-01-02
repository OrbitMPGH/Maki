import { useEffect, useId, useLayoutEffect, useRef, useState, type ReactNode } from 'react'
import { NumberInput, SegmentedControl } from '@mantine/core'
import { Plural, useLingui } from '@lingui/react/macro'
import {
  IconAdjustments,
  IconAdjustmentsHorizontal,
  IconBell,
  IconBook,
  IconBookmarks,
  IconBooks,
  IconCalendar,
  IconChecks,
  IconClock,
  IconDeviceTv,
  IconDownload,
  IconEye,
  IconEyeOff,
  IconFeather,
  IconFileText,
  IconFolder,
  IconPlugConnected,
  IconRanking,
  IconSettings,
  IconShield,
  IconSortAscendingNumbers,
  IconStar,
  IconTag,
  IconTags,
  IconWorld,
} from '../../lib/icons'
import { formatDecimal } from '../../format'
import { useRatingFormat } from '../../api/ratings'
import { DrillPanes } from '../ui/DrillPanes'
import { Drawer } from '../ui/Drawer'
import { DrillBack, DrillChoices, DrillField, DrillRow, useDrillPages, type DrillChoice } from '../ui/DrillPanel'
import {
  DrillFooter,
  DrillGroup,
  DrillMultiChoices,
  DrillNumberRange,
  DrillSearch,
  DrillSliderLines,
  DrillSliderRange,
  DrillSwitch,
  DrillTriChoices,
} from '../ui/DrillControls'
import { TagChip, TagChips } from '../ui/TagChip'
import {
  useFilterText,
  useActiveFilterChips,
  type ActiveFilterChip,
  type FilterOption,
  type LibraryFilterOptions,
  type LibraryFilterPanelProps,
  type LibraryFilterSetters,
  type LibraryFilterValues,
} from './libraryFilterChips'

export {
  useActiveFilterChips,
  type ActiveFilterChip,
  type FilterOption,
  type LibraryFilterOptions,
  type LibraryFilterPanelProps,
  type LibraryFilterSetters,
  type LibraryFilterValues,
}

const PAGES = [
  'root',
  'myRating',
  'read',
  'contentRating',
  'chapters',
  'year',
  'community',
  'anime',
  'credits',
  'publishers',
  'genres',
  'tags',
  'metaTags',
  'addedWithin',
  'monitored',
  'completeness',
  'qualityProfile',
  'incognito',
  'muted',
  'overrides',
  'rootFolders',
  'sourceState',
  'clash',
  'sources',
  'fileSources',
] as const
type FilterPage = (typeof PAGES)[number]
const PARENTS = Object.fromEntries(PAGES.map((p) => [p, 'root'])) as Record<FilterPage, FilterPage>

/** The long lists render this many matches, as the old dropdowns did; search narrows the rest. */
const LIST_LIMIT = 100
/** Lists longer than this get a search box. */
const SEARCH_FROM = 8
const TOP_GENRES = 8

/** The picked values that are not among the options (a saved filter, a renamed source) stay listed so they can be cleared. */
function withPicked(options: FilterOption[], picked: string[]): FilterOption[] {
  const known = new Set(options.map((o) => o.value))
  const stale = picked.filter((v) => !known.has(v))
  return stale.length ? [...options, ...stale.map((v) => ({ value: v, label: v }))] : options
}

function visibleChoices(options: FilterOption[], picked: string[], query: string): DrillChoice[] {
  const q = query.trim().toLocaleLowerCase()
  const matches = q ? options.filter((o) => o.label.toLocaleLowerCase().includes(q)) : options
  const shown = matches.slice(0, LIST_LIMIT)
  const shownSet = new Set(shown.map((o) => o.value))
  const pickedBeyond = matches.filter((o) => picked.includes(o.value) && !shownSet.has(o.value))
  return [...shown, ...pickedBeyond].map((o) => ({ value: o.value, label: o.label }))
}

/**
 * The Library's filters on the drill grammar: chip rows for the filters people reach for most, then
 * one row per filter that opens its page inside the drawer. Every control writes the page's state
 * straight away, so the grid behind and the footer count follow as you go.
 */
export function LibraryFilterPanel({
  opened,
  onClose,
  values: v,
  set,
  options,
  hasCommunityRatings,
  readTracking,
  showRootFolder,
  shownCount,
  activeCount,
  onReset,
  onManageTags,
}: LibraryFilterPanelProps) {
  const { t } = useLingui()
  const { precision: ratingPrecision } = useRatingFormat(opened)
  const pages = useDrillPages<FilterPage>('root', PARENTS)
  const { page, open, back, backRef } = pages

  const [wasOpened, setWasOpened] = useState(opened)
  if (opened !== wasOpened) {
    setWasOpened(opened)
    if (opened) pages.reset()
  }

  // The root page comes back at the scroll position it was left at, so the row that opened a page is on screen.
  const scrollRef = useRef<HTMLDivElement>(null)
  const rootScroll = useRef(0)
  const lastPage = useRef<FilterPage>(page)
  useLayoutEffect(() => {
    const el = scrollRef.current
    if (!el || lastPage.current === page) return
    el.scrollTop = page === 'root' ? rootScroll.current : 0
    lastPage.current = page
  }, [page])
  const openPage = (to: FilterPage) => {
    rootScroll.current = scrollRef.current?.scrollTop ?? 0
    open(to)
  }

  // Mantine's own Escape is off on a sub-page, so there Escape steps back one page instead of closing.
  useEffect(() => {
    if (!opened || page === 'root') return
    const onKey = (event: KeyboardEvent) => {
      if (event.key !== 'Escape' || event.isComposing) return
      event.preventDefault()
      back()
    }
    window.addEventListener('keydown', onKey, true)
    return () => window.removeEventListener('keydown', onKey, true)
  }, [opened, page, back])

  const {
    any,
    formatRatingBound,
    percent,
    animeOptions,
    clashOptions,
    monitoredOptions,
    completenessOptions,
    incognitoOptions,
    mutedOptions,
    text,
  } = useFilterText(v, options)

  const row = (target: FilterPage, icon: Parameters<typeof DrillRow>[0]['icon'], label: string, value: ReactNode) => (
    <DrillRow
      ref={pages.rowRef(target)}
      icon={icon}
      label={label}
      value={value ?? any}
      active={value != null}
      onClick={() => openPage(target)}
    />
  )

  const statusChips = withPicked(options.statuses, v.status)
  const typeChips = withPicked(options.types, v.types)
  const topGenres = options.genres.slice(0, TOP_GENRES)
  const genreChips = withPicked(
    topGenres,
    v.genres.filter((g) => !topGenres.some((o) => o.value === g)),
  ).map((o) => ({ ...o, label: o.name ?? o.label }))
  const toggle = (list: string[], value: string) => (list.includes(value) ? list.filter((x) => x !== value) : [...list, value])

  const sub = (title: string, children: ReactNode, help?: ReactNode) => (
    <div>
      <DrillBack ref={backRef} title={title} onBack={back} />
      {help && <div className="drill-field-help library-filter-help">{help}</div>}
      {children}
    </div>
  )
  const single = (title: string, opts: FilterOption[], value: string, onPick: (value: string) => void, help?: ReactNode) =>
    sub(
      title,
      <DrillChoices
        label={title}
        value={value}
        options={opts}
        onPick={(picked) => {
          onPick(picked)
          back()
        }}
      />,
      help,
    )
  const matchField = (label: string, mode: string, onChange: (mode: string) => void) => (
    <DrillField icon={IconAdjustmentsHorizontal} title={t({ message: 'Match', context: 'any or all of the rules' })}>
      <SegmentedControl
        aria-label={t`Match mode for ${label}`}
        size="xs"
        fullWidth
        value={mode}
        onChange={onChange}
        data={options.matchModes}
      />
    </DrillField>
  )

  const content = (() => {
    switch (page) {
      case 'root':
        return (
          <div className="library-filter-root">
            {statusChips.length > 0 && (
              <DrillGroup heading={t`Status`}>
                <TagChips className="library-filter-chips">
                  {statusChips.map((o) => (
                    <TagChip key={o.value} active={v.status.includes(o.value)} onClick={() => set.status(toggle(v.status, o.value))}>
                      {o.label}
                    </TagChip>
                  ))}
                </TagChips>
              </DrillGroup>
            )}
            <DrillGroup heading={t`Reading status`}>
              <TagChips className="library-filter-chips">
                {withPicked(options.readingStatuses, v.readingStatuses).map((o) => (
                  <TagChip
                    key={o.value}
                    active={v.readingStatuses.includes(o.value)}
                    onClick={() => set.readingStatuses(toggle(v.readingStatuses, o.value))}
                  >
                    {o.label}
                  </TagChip>
                ))}
              </TagChips>
            </DrillGroup>
            {typeChips.length > 0 && (
              <DrillGroup heading={t`Type`}>
                <TagChips className="library-filter-chips">
                  {typeChips.map((o) => (
                    <TagChip key={o.value} active={v.types.includes(o.value)} onClick={() => set.types(toggle(v.types, o.value))}>
                      {o.label}
                    </TagChip>
                  ))}
                </TagChips>
              </DrillGroup>
            )}
            {genreChips.length > 0 && (
              <DrillGroup heading={t`Genres`}>
                <TagChips className="library-filter-chips">
                  {genreChips.map((o) => {
                    const on = v.genres.includes(o.value)
                    return (
                      <TagChip
                        key={o.value}
                        active={on}
                        onClick={() => {
                          set.genres(toggle(v.genres, o.value))
                          if (!on && v.excludeGenres.includes(o.value))
                            set.excludeGenres(v.excludeGenres.filter((g) => g !== o.value))
                        }}
                      >
                        {o.label}
                      </TagChip>
                    )
                  })}
                </TagChips>
              </DrillGroup>
            )}

            <DrillGroup heading={t`Reading`}>
              {row('myRating', IconStar, t`My rating`, text.myRating)}
              {readTracking && row('read', IconBook, t`Read`, text.read)}
            </DrillGroup>
            <DrillGroup heading={t`About the series`}>
              {row('contentRating', IconShield, t`Content rating`, text.contentRating)}
              {row('chapters', IconFileText, t`Chapters`, text.chapters)}
              {row('year', IconCalendar, t`Year`, text.year)}
              {hasCommunityRatings &&
                row('community', IconRanking, t`Community score`, text.community)}
              {row('anime', IconDeviceTv, t`Anime adaptation`, text.anime)}
              {row('credits', IconFeather, t`Author or artist`, text.credits)}
              {row('publishers', IconBooks, t`Publisher`, text.publishers)}
            </DrillGroup>
            <DrillGroup heading={t`Tags and genres`}>
              {row('genres', IconBookmarks, t`Genres`, text.genres)}
              {row('tags', IconTag, t`Your tags`, text.tags)}
              {row('metaTags', IconTags, t`Tags`, text.metaTags)}
            </DrillGroup>
            <DrillGroup heading={t`Library state`}>
              {row('addedWithin', IconClock, t`Added within (days)`, text.addedWithin)}
              {row('monitored', IconEye, t`Monitoring`, text.monitored)}
              {row('completeness', IconChecks, t`Completeness`, text.completeness)}
              {row('qualityProfile', IconAdjustments, t`Quality profile`, text.qualityProfile)}
              {row('incognito', IconEyeOff, t`Incognito`, text.incognito)}
              {row('muted', IconBell, t`Notifications`, text.muted)}
              {row('overrides', IconSettings, t`Own settings`, text.overrides)}
              {showRootFolder && row('rootFolders', IconFolder, t`Root folder`, text.rootFolders)}
            </DrillGroup>
            <DrillGroup heading={t`Files and sources`}>
              {row('sourceState', IconPlugConnected, t`Source state`, text.sourceState)}
              {row('clash', IconSortAscendingNumbers, t`Chapter numbering`, text.clash)}
              {row('sources', IconWorld, t`Sources`, text.sources)}
              {row('fileSources', IconDownload, t`Downloaded from`, text.fileSources)}
            </DrillGroup>
          </div>
        )
      case 'myRating':
        return sub(
          t`My rating`,
          <DrillField icon={IconStar} title={t`My rating`}>
            <SegmentedControl
              aria-label={t`My rating`}
              size="xs"
              fullWidth
              value={v.ratingState}
              onChange={set.ratingState}
              data={options.ratingStates}
            />
            {v.ratingState === 'rated' && (
              <DrillSliderLines
                min={1}
                max={10}
                step={ratingPrecision === 'decimal' ? 0.5 : 1}
                value={v.ratingRange}
                onChange={set.ratingRange}
                fromLabel={t`My rating from`}
                toLabel={t`My rating to`}
                format={formatRatingBound}
              />
            )}
          </DrillField>,
        )
      case 'read':
        return sub(
          t`Read`,
          <DrillSliderRange
            icon={IconBook}
            title={t`Read`}
            help={t`Leave at 0–100% to ignore.`}
            min={0}
            max={100}
            step={5}
            value={v.readRange}
            onChange={set.readRange}
            fromLabel={t`Read from`}
            toLabel={t`Read to`}
            format={percent}
          />,
        )
      case 'community': {
        const title = t`Community score`
        return sub(
          title,
          <DrillSliderRange
            icon={IconRanking}
            title={title}
            help={t`Leave at 0–10 to ignore. Narrowing it hides series without a score.`}
            min={0}
            max={10}
            step={0.5}
            value={v.communityRange}
            onChange={set.communityRange}
            fromLabel={t`Rating from`}
            toLabel={t`Rating to`}
            format={formatDecimal}
          />,
        )
      }
      case 'contentRating':
        return sub(
          t`Content rating`,
          <DrillMultiChoices
            label={t`Content rating`}
            value={v.contentRatings}
            options={withPicked(options.contentRatings, v.contentRatings)}
            onChange={set.contentRatings}
          />,
        )
      case 'chapters':
        return sub(
          t`Chapters`,
          <DrillNumberRange
            icon={IconFileText}
            title={t`Chapters`}
            from={{ label: t`Minimum chapters`, placeholder: t`Min`, value: v.chapterMin, onChange: set.chapterMin }}
            to={{ label: t`Maximum chapters`, placeholder: t`Max`, value: v.chapterMax, onChange: set.chapterMax }}
            inputProps={{ min: 0, allowDecimal: false }}
          >
            <SegmentedControl
              aria-label={t`Chapters`}
              size="xs"
              fullWidth
              value={v.chapterMode}
              onChange={set.chapterMode}
              data={options.chapterModes}
              mb="xs"
            />
          </DrillNumberRange>,
        )
      case 'year':
        return sub(
          t`Year`,
          <DrillNumberRange
            icon={IconCalendar}
            title={t`Year`}
            help={t`Series without a year drop out once one is set.`}
            from={{ label: t`Earliest year`, placeholder: t`From`, value: v.yearMin, onChange: set.yearMin }}
            to={{ label: t`Latest year`, placeholder: t`To`, value: v.yearMax, onChange: set.yearMax }}
            inputProps={{ min: 0, max: 9999, allowDecimal: false, allowNegative: false, thousandSeparator: false }}
          />,
        )
      case 'addedWithin':
        return sub(
          t`Added within (days)`,
          <DrillField icon={IconClock} title={t`Added within (days)`}>
            <NumberInput
              aria-label={t`Added within (days)`}
              className="field-default-value"
              placeholder={t`Any time`}
              min={1}
              allowDecimal={false}
              allowNegative={false}
              value={v.addedWithin ?? ''}
              onChange={(n) => set.addedWithin(n === '' || Number.isNaN(Number(n)) ? null : Number(n))}
            />
          </DrillField>,
        )
      case 'anime':
        return single(t`Anime adaptation`, animeOptions, v.anime, set.anime)
      case 'clash':
        return single(
          t`Chapter numbering`,
          clashOptions,
          v.clash,
          set.clash,
          t`Sources that number the same chapters differently`,
        )
      case 'monitored':
        return single(t`Monitoring`, monitoredOptions, v.monitored, set.monitored)
      case 'completeness':
        return single(t`Completeness`, completenessOptions, v.completeness, set.completeness)
      case 'qualityProfile':
        return single(t`Quality profile`, withPicked(options.qualityProfiles, [v.qualityProfile]), v.qualityProfile, set.qualityProfile)
      case 'incognito':
        return single(t`Incognito`, incognitoOptions, v.incognito, set.incognito)
      case 'muted':
        return single(t`Notifications`, mutedOptions, v.muted, set.muted)
      case 'sourceState':
        return single(
          t`Source state`,
          options.sourceStates,
          v.sourceState,
          set.sourceState,
          t`Counts both switches: the per-series link and the global source toggle`,
        )
      case 'credits':
        return (
          <ListPage title={t`Author or artist`} back={sub} options={options.credits} value={v.credits} onChange={set.credits} />
        )
      case 'publishers':
        return (
          <ListPage title={t`Publisher`} back={sub} options={options.publishers} value={v.publishers} onChange={set.publishers} />
        )
      case 'overrides':
        return (
          <ListPage
            title={t`Own settings`}
            help={t`Series that override the default for this`}
            back={sub}
            options={options.overrides}
            value={v.overrides}
            onChange={set.overrides}
          />
        )
      case 'rootFolders':
        return (
          <ListPage title={t`Root folder`} back={sub} options={options.rootFolders} value={v.rootFolders} onChange={set.rootFolders} />
        )
      case 'metaTags':
        return (
          <ListPage
            title={t`Tags`}
            help={t`From the metadata provider, not your own tags`}
            back={sub}
            options={options.metaTags}
            value={v.metaTags}
            onChange={set.metaTags}
            match={v.metaTags.length > 1 ? matchField(t`Tags`, v.metaTagMatch, set.metaTagMatch) : null}
          />
        )
      case 'sources':
        return (
          <ListPage
            title={t`Sources`}
            help={t`Linked to the series, enabled or not`}
            back={sub}
            options={options.sources}
            value={v.sources}
            onChange={set.sources}
            match={v.sources.length > 1 ? matchField(t`Sources`, v.sourceMatch, set.sourceMatch) : null}
          />
        )
      case 'fileSources':
        return (
          <ListPage
            title={t`Downloaded from`}
            help={t`Where the files on disk came from, which can outlive the link`}
            back={sub}
            options={options.fileSources}
            value={v.fileSources}
            onChange={set.fileSources}
            match={v.fileSources.length > 1 ? matchField(t`Downloaded from`, v.fileSourceMatch, set.fileSourceMatch) : null}
          />
        )
      case 'genres':
        return (
          <ListPage
            title={t`Genres`}
            help={t`Tap once to include, again to leave out, a third time to clear.`}
            back={sub}
            options={options.genres}
            value={v.genres}
            exclude={v.excludeGenres}
            onTriChange={(inc, exc) => {
              set.genres(inc)
              set.excludeGenres(exc)
            }}
            match={v.genres.length > 1 ? matchField(t`Genres`, v.genreMatch, set.genreMatch) : null}
          />
        )
      case 'tags':
        return (
          <ListPage
            title={t`Your tags`}
            help={t`Tap once to include, again to leave out, a third time to clear.`}
            back={sub}
            options={options.tags}
            value={v.tags}
            exclude={v.excludeTags}
            disabled={v.untaggedOnly}
            onTriChange={(inc, exc) => {
              set.tags(inc)
              set.excludeTags(exc)
            }}
            before={
              <DrillSwitch
                label={t`Untagged only`}
                checked={v.untaggedOnly}
                onChange={set.untaggedOnly}
              />
            }
            match={!v.untaggedOnly && v.tags.length > 1 ? matchField(t`Your tags`, v.tagMatch, set.tagMatch) : null}
            after={
              onManageTags && (
                <DrillRow icon={IconSettings} label={t`Manage tags`} chevron={false} onClick={onManageTags} />
              )
            }
          />
        )
    }
  })()

  return (
    <Drawer
      opened={opened}
      onClose={onClose}
      position="right"
      size="sm"
      title={t`Filters`}
      closeOnEscape={page === 'root'}
      dirty={false}
      classNames={{ content: 'library-filter-drawer', body: 'library-filter-drawer-body' }}
    >
      <div className="library-filter-frame">
        <div ref={scrollRef} className="library-filter-scroll">
          <DrillPanes page={page} depth={pages.depth} bleed={4} easeHeight={false}>
            {content}
          </DrillPanes>
        </div>
        <DrillFooter
          onReset={onReset}
          resetDisabled={activeCount === 0}
          status={<Plural value={shownCount} one="# series" other="# series" />}
          onDone={onClose}
        />
      </div>
    </Drawer>
  )
}

/** A page of many choices: an optional switch and Match field, a search box once the list is long, then the list. */
function ListPage({
  title,
  help,
  back,
  options,
  value,
  onChange,
  exclude,
  onTriChange,
  disabled,
  before,
  match,
  after,
}: {
  title: string
  help?: ReactNode
  back: (title: string, children: ReactNode, help?: ReactNode) => ReactNode
  options: FilterOption[]
  value: string[]
  onChange?: (value: string[]) => void
  exclude?: string[]
  onTriChange?: (include: string[], exclude: string[]) => void
  disabled?: boolean
  before?: ReactNode
  match?: ReactNode
  after?: ReactNode
}) {
  const { t } = useLingui()
  const helpId = useId()
  const [query, setQuery] = useState('')
  const picked = [...value, ...(exclude ?? [])]
  const all = withPicked(options, picked)
  const choices = visibleChoices(all, picked, query)
  const list =
    all.length === 0 ? (
      <div className="drill-field-help library-filter-help">{t`None available`}</div>
    ) : choices.length === 0 ? (
      <div className="drill-field-help library-filter-help">{t`No matches`}</div>
    ) : onTriChange ? (
      <DrillTriChoices
        label={title}
        include={value}
        exclude={exclude ?? []}
        options={choices}
        onChange={onTriChange}
        disabled={disabled}
        describedBy={helpId}
      />
    ) : (
      <DrillMultiChoices label={title} value={value} options={choices} onChange={onChange ?? (() => {})} disabled={disabled} />
    )
  return back(
    title,
    <>
      {before}
      {match}
      {all.length > SEARCH_FROM && <DrillSearch label={t`Search ${title}`} placeholder={t`Search`} value={query} onChange={setQuery} />}
      {list}
      {after}
    </>,
    onTriChange && help ? <span id={helpId}>{help}</span> : help,
  )
}
