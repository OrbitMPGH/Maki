import { Button, Checkbox, Collapse, Skeleton, Text, UnstyledButton } from '@mantine/core'
import { useRef, useState, type MouseEvent } from 'react'
import { Link } from 'react-router-dom'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { plural } from '@lingui/core/macro'
import {
  useHealthData,
  type SeriesFilesAction,
  type SeriesFilesPage,
  type SeriesFilesRow,
  type SeriesMap,
} from '../../api/health'
import {
  IconBook,
  IconChevronDown,
  IconCircleCheck,
  IconClock,
  IconDownload,
  IconEye,
  IconEyeOff,
  IconFileImport,
  IconFolder,
  IconListDetails,
  IconRefresh,
  IconScan,
  IconStethoscope,
  IconTrash,
  IconWorld,
} from '../../lib/icons'
import { isUniform } from '../../lib/healthMap'
import { mapPick } from '../../lib/healthPicks'
import type { PaneAction } from '../../components/ui/DetailPane'
import { ListError } from '../../components/ui/ListState'
import { Menu } from '../../components/ui/Menu'
import { OverflowButton } from '../../components/ui/OverflowButton'
import { Panel } from '../../components/ui/Panel'
import { Reflow } from '../../components/ui/Reflow'
import { SeriesLine } from '../../components/ui/SeriesLine'
import { SkeletonSwap } from '../../components/ui/SkeletonSwap'
import { formatNumber } from '../../format'
import { FileMap, FileStrip } from './FileMap'
import { MenuAction } from './parts'
import { GROUP_ICON, groupCount, PAGE_SIZE } from './shared'
import type { FileDetails } from './useFileDetails'
import type { FilesTabState, SeriesRun } from './useFilesTab'

/** Kinds a row has room for. */
const KINDS = 2
/** What one call takes. */
const CALL_MAX = 500

const CONTROLS = 'a[href], button, input, label'

/** One row per series with something to look at, and the files no series owns at the end. */
export function SeriesRows({
  data,
  list,
  details,
  showLoose,
}: {
  data: SeriesFilesPage
  list: FilesTabState
  details: FileDetails
  /** Lists the files of no series one by one. */
  showLoose: () => void
}) {
  const { t } = useLingui()
  const { page, seriesStale, pagePicked, pickedOnPage, togglePage, pagePickBox } = list
  const rows = useRef<HTMLUListElement>(null)
  const { items, loose, total } = data
  return (
    <Panel p={0} className="table-panel filter-results" data-stale={seriesStale || undefined} aria-busy={seriesStale || undefined}>
      <div className="health-series-head">
        <Checkbox
          ref={pagePickBox}
          aria-label={t`Select every series on this page`}
          disabled={seriesStale || items.length === 0}
          checked={pagePicked}
          indeterminate={pickedOnPage > 0 && !pagePicked}
          onChange={(e) => togglePage(e.currentTarget.checked)}
        />
        <Trans>Series</Trans>
      </div>
      <ul ref={rows} className="health-series-list">
        <Reflow within={rows} kind="row">
          {items.map((row) => (
            <Row key={row.id} row={row} list={list} details={details} />
          ))}
        </Reflow>
        {loose && page * PAGE_SIZE >= total && <LooseRow loose={loose} showLoose={showLoose} />}
      </ul>
    </Panel>
  )
}

function Row({ row, list, details }: { row: SeriesFilesRow; list: FilesTabState; details: FileDetails }) {
  const { t } = useLingui()
  const { expanded, setExpanded, seriesPicks, seriesStale, toggleSeries, seriesPending, runSeries } = list
  const { id, title, files, total, groups, runs, offline, actions } = row
  const open = expanded.has(id)
  const picked = seriesPicks.get(id) ?? 0
  const allPicked = picked >= files
  const mapId = `health-map-${id}`
  const listed = formatNumber(files)
  const more = groups.slice(KINDS)
  const moreFiles = more.reduce((sum, group) => sum + group.count, 0)

  const toggleOpen = () =>
    setExpanded((now) => {
      const next = new Set(now)
      if (!next.delete(id)) next.add(id)
      return next
    })
  const pressRow = (event: MouseEvent<HTMLElement>) => {
    if ((event.target as Element).closest(CONTROLS)) return
    // Letting go after marking text in the row.
    if (window.getSelection()?.isCollapsed === false) return
    toggleOpen()
  }

  const run = (what: SeriesRun): Pick<PaneAction, 'loading' | 'onRun'> => ({
    loading: seriesPending(row, what),
    onRun: () => void runSeries(row, what),
  })
  const actionOf = ({ kind, count, fileId }: SeriesFilesAction): PaneAction => {
    const opens = () => {
      if (fileId == null) return
      if (!open) toggleOpen()
      details.openFile(fileId, id)
    }
    switch (kind) {
      case 'download':
        return { label: plural(count, { one: 'Download # again', other: 'Download # again' }), icon: IconDownload, ...run('download') }
      case 'sources':
        return { label: t`Find sources`, icon: IconWorld, ...run('sources') }
      case 'import':
        return { label: plural(count, { one: 'Import #', other: 'Import #' }), icon: IconFileImport, ...run('import') }
      case 'records': {
        const max = CALL_MAX
        return {
          label: count > max ? t`Update the first ${max} records` : plural(count, { one: 'Update # record', other: 'Update # records' }),
          icon: IconRefresh,
          ...run('records'),
        }
      }
      case 'compare':
        return { label: plural(count, { one: 'Compare #', other: 'Compare #' }), icon: IconEye, onRun: opens }
      case 'look':
        return { label: plural(count, { one: 'Look at #', other: 'Look at #' }), icon: IconEye, onRun: opens }
    }
  }
  const [first, ...rest] = actions.map(actionOf)
  const tooMany = files > CALL_MAX ? t`No more than 500 files at a time` : undefined
  const others: PaneAction[] = [
    { label: t`Rescan`, icon: IconScan, ...run('rescan') },
    { label: t`Verify`, icon: IconStethoscope, ...run('verify') },
    { label: t`Acknowledge`, icon: IconCircleCheck, reason: tooMany, ...run('acknowledged') },
    { label: t`Ignore`, icon: IconEyeOff, reason: tooMany, ...run('ignored') },
  ]
  const FirstIcon = first?.icon
  const noSource = actions.some((action) => action.kind === 'sources')
  const recordsOnly = groups.every(({ group }) => group === 'missing')

  return (
    <li data-reflow={`health-series:${id}`} data-selected={(files > 0 && allPicked) || undefined}>
      <div className="health-series-row" onClick={pressRow}>
        <Checkbox
          className="health-series-tick"
          aria-label={t`Select ${title}`}
          disabled={seriesStale}
          checked={allPicked}
          indeterminate={picked > 0 && !allPicked}
          onChange={(e) => void toggleSeries([row], e.currentTarget.checked)}
        />
        <SeriesLine
          className="health-series-line"
          title={title}
          titleLines={1}
          coverUrl={row.coverUrl ?? null}
          link={false}
          meta={[
            plural(total, { one: `${listed} of # file`, other: `${listed} of # files` }),
            noSource && t`No enabled source`,
          ]}
          metaLines={2}
        />
        <ul className="health-series-kinds">
          {groups.slice(0, KINDS).map(({ group, count }) => {
            const KindIcon = GROUP_ICON[group]
            return (
              <li key={group} data-group={group}>
                <KindIcon size={14} aria-hidden />
                {groupCount(group, count)}
              </li>
            )
          })}
          {more.length > 0 && (
            <li>
              <Plural value={moreFiles} one="and # more" other="and # more" />
            </li>
          )}
        </ul>
        <div className="health-series-strip">{!isUniform(runs) && <FileStrip runs={runs} />}</div>
        <div className="health-series-actions">
          {offline ? (
            <Text size="sm" c="var(--ink-3)" className="health-on-hold">
              <IconClock size={16} aria-hidden />
              <Trans>On hold</Trans>
            </Text>
          ) : (
            first && (
              <Button
                size="xs"
                variant="default"
                leftSection={FirstIcon && <FirstIcon size={16} />}
                loading={first.loading}
                disabled={seriesStale}
                onClick={first.onRun}
              >
                {first.label}
              </Button>
            )
          )}
          <Menu position="bottom-end" withinPortal sheetTitle={title}>
            <Menu.Target>
              <OverflowButton size={30} disabled={seriesStale} aria-label={t`More actions for ${title}`} data-reflow-focus />
            </Menu.Target>
            <Menu.Dropdown>
              {rest.map((action) => (
                <MenuAction key={action.label} action={action} />
              ))}
              {rest.length > 0 && <Menu.Divider />}
              {others.map((action) => (
                <MenuAction key={action.label} action={action} />
              ))}
              <Menu.Divider />
              <Menu.Item component={Link} to={`/series/${id}`} leftSection={<IconBook size={16} />}>
                <Trans>Open series</Trans>
              </Menu.Item>
              {/* Nothing of an offline folder can be deleted. */}
              {!offline && (
                <MenuAction
                  action={{
                    label: recordsOnly
                      ? plural(files, { one: 'Clear # record', other: 'Clear # records' })
                      : plural(files, { one: 'Delete # file', other: 'Delete # files' }),
                    icon: IconTrash,
                    danger: true,
                    ...run('delete'),
                  }}
                />
              )}
            </Menu.Dropdown>
          </Menu>
        </div>
        <UnstyledButton
          className="health-series-toggle"
          aria-expanded={open}
          aria-controls={mapId}
          aria-label={t`Show the files of ${title}`}
          onClick={toggleOpen}
        >
          <IconChevronDown size={16} className="health-disclosure-chevron" data-open={open || undefined} aria-hidden />
        </UnstyledButton>
      </div>
      <Collapse expanded={open} id={mapId}>
        <MapPart row={row} shown={open} list={list} details={details} />
      </Collapse>
    </li>
  )
}

/** The map under a row. It loads when the row opens and stays while the row closes. */
function MapPart({ row, shown, list, details }: { row: SeriesFilesRow; shown: boolean; list: FilesTabState; details: FileDetails }) {
  const { t } = useLingui()
  const { mapPath, selected, toggle, seriesStale } = list
  const [wasShown, setWasShown] = useState(shown)
  if (shown && !wasShown) setWasShown(true)
  const map = useHealthData<SeriesMap>(mapPath(row.id), shown, false, true)
  if (!wasShown) return null
  const data = map.data?.id === row.id ? map.data : undefined
  return (
    <div className="health-series-open">
      {!data && map.isError ? (
        <ListError title={t`Couldn't load the files of this series`} error={map.error} onRetry={map.refetch} retrying={map.isFetching} />
      ) : (
        <SkeletonSwap loading={!data} skeleton={<Skeleton h={96} aria-hidden />}>
          {data && (
            <FileMap
              map={data}
              open={details.opened ? details.id : null}
              selected={selected}
              follows={details.beside}
              reveal={details.reveal}
              onOpen={(file) => details.openFile(file.id, row.id)}
              onPick={(file) => {
                if (!seriesStale && !map.isPlaceholderData) toggle([mapPick(file, row.id)], !selected.has(file.id))
              }}
            />
          )}
        </SkeletonSwap>
      )}
    </div>
  )
}

function LooseRow({ loose, showLoose }: { loose: NonNullable<SeriesFilesPage['loose']>; showLoose: () => void }) {
  const { files, folders, names, groups } = loose
  const left = folders - names.length
  const list = names.map((name) => name || '/').join(', ')
  return (
    <li>
      <div className="health-series-row" data-loose>
        <SeriesLine
          className="health-series-line"
          title={
            <Trans>
              <Plural value={files} one="# file" other="# files" /> in <Plural value={folders} one="# folder" other="# folders" /> without a
              series
            </Trans>
          }
          titleLines={1}
          visual={
            <span className="health-series-folder" aria-hidden>
              <IconFolder size={18} />
            </span>
          }
          meta={[left > 0 ? <Plural key="names" value={left} one={`${list} and # more`} other={`${list} and # more`} /> : list]}
        />
        <div className="health-series-actions">
          <Button size="xs" variant="subtle" leftSection={<IconListDetails size={16} />} onClick={showLoose}>
            <Trans>Show files</Trans>
          </Button>
          {groups.some((group) => group.group === 'unlinked') && (
            <Button component={Link} to="/import" size="xs" variant="default" leftSection={<IconFileImport size={16} />}>
              <Trans>Import page</Trans>
            </Button>
          )}
        </div>
      </div>
    </li>
  )
}
