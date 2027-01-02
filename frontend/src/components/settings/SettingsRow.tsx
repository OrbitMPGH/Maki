import '../../styles/settings.css'
import { useId, useState, type ReactNode } from 'react'
import { Collapse, Skeleton, UnstyledButton } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { IconChevronDown, IconChevronRight } from '../../lib/icons'
import { EmptyState } from '../ui/EmptyState'
import { ListError, listState, type ListQuery } from '../ui/ListState'
import { StatusDot } from '../ui/StatusDot'
import { UnsavedSettingsContext, useUnsavedInside } from './SaveButton'
import { SettingsFold } from './SettingsFold'

export interface RowStatus {
  /** A status token stem: `ok`, `info`, `warn`, `danger` or `neutral`. */
  tone: string
  label: string
}

/**
 * Hairline-divided rows that fill a settings panel edge to edge, instead of a card per item inside
 * the card. Give the section `panelProps={{ p: 0 }}` and wrap padded fields in `SettingsRowsBlock`.
 */
export function SettingsRows({ children }: { children: ReactNode }) {
  return <div className="settings-rows">{children}</div>
}

export function SettingsRowsBlock({ children }: { children: ReactNode }) {
  return <div className="settings-rows-block">{children}</div>
}

/**
 * A settings-rows list fed by one query: row-shaped bars while pending, ListError when it failed,
 * otherwise the rows (and their empty state) the caller draws.
 */
export function SettingsRowsState({
  query,
  errorTitle,
  rows = 2,
  children,
}: {
  query: ListQuery
  errorTitle: string
  /** How many bars while pending: the rows a typical install has, so the card does not grow on load. */
  rows?: number
  children: ReactNode
}) {
  const { t } = useLingui()
  const phase = listState(query)
  if (phase === 'pending') {
    return (
      <div className="settings-rows delayed-fallback" aria-busy>
        {Array.from({ length: rows }, (_, i) => (
          <div key={i} className="settings-row">
            <div className="settings-row-head">
              <div className="settings-row-text">
                <Skeleton h={16} w={180} maw="100%" radius="sm" />
                <Skeleton h={12} w={260} maw="100%" radius="sm" />
              </div>
            </div>
          </div>
        ))}
      </div>
    )
  }
  if (phase === 'offline') {
    return (
      <SettingsRowsBlock>
        <EmptyState compact title={t`Not available offline`} />
      </SettingsRowsBlock>
    )
  }
  if (phase === 'error') {
    return (
      <SettingsRowsBlock>
        <ListError title={errorTitle} error={query.error} onRetry={query.refetch} retrying={query.isFetching} />
      </SettingsRowsBlock>
    )
  }
  return children
}

/**
 * One item in `SettingsRows`: its name, optional chips, a status as a dot and a word, a one-line
 * summary, and the item's own fields when opened. With `onOpen` it opens a window instead. Without either the
 * row is a plain line.
 * `lazy` mounts the body only while open, so reopening starts from the saved values. Closed by its own
 * header with something unsaved in it, it stays as it is and the row says so; Cancel in the body drops it.
 */
export function SettingsRow({
  lead,
  icon,
  title,
  chips,
  status,
  note,
  summary,
  opened = false,
  onToggle,
  onOpen,
  lazy,
  unsaved: unsavedOutside = false,
  aside,
  children,
}: {
  /** A small picture of the item, before its name. */
  lead?: ReactNode
  /** Whose row it is, as a mark or an icon in a tile before the name. */
  icon?: ReactNode
  title: ReactNode
  chips?: ReactNode
  status?: RowStatus | null
  /** A few quiet words at the row's end, before the status: when it last did its work, how many use it. */
  note?: ReactNode
  summary?: ReactNode
  opened?: boolean
  onToggle?: () => void
  /** Opens the item in a window of its own. */
  onOpen?: () => void
  lazy?: boolean
  /** Something typed in it isn't saved, for text that is kept outside the body. Fields in the body report for themselves. */
  unsaved?: boolean
  /** Controls at the end of a plain row (no `onToggle`). */
  aside?: ReactNode
  children?: ReactNode
}) {
  const bodyId = useId()
  const expandable = onToggle !== undefined && children !== undefined
  const [unsavedInside, relay] = useUnsavedInside()
  const unsaved = unsavedInside || unsavedOutside
  const [kept, setKept] = useState(false)

  const tile = icon && (
    <span className="settings-row-icon" aria-hidden>
      {icon}
    </span>
  )
  const text = (
    <span className="settings-row-text">
      <span className="settings-row-line">
        <span className="settings-row-title">{title}</span>
        {chips}
      </span>
      {summary && <span className="settings-row-summary">{summary}</span>}
    </span>
  )
  const state = (status || note) && (
    <span className="settings-row-status">
      {note && <span className="settings-row-note">{note}</span>}
      {status && <StatusDot tone={status.tone}>{status.label}</StatusDot>}
    </span>
  )

  return (
    <div className="settings-row" data-open={(expandable && opened) || undefined}>
      {expandable ? (
        <UnstyledButton
          className="settings-row-head"
          aria-expanded={opened}
          aria-controls={bodyId}
          onClick={() => {
            setKept(opened && unsaved)
            onToggle()
          }}
        >
          {lead ?? tile}
          {text}
          {state}
          {!opened && unsaved && (
            <span className="save-control-hint">
              <Trans>Not saved</Trans>
            </span>
          )}
          <IconChevronDown size={16} className="settings-row-chevron" aria-hidden />
        </UnstyledButton>
      ) : onOpen ? (
        <UnstyledButton className="settings-row-head" aria-haspopup="dialog" onClick={onOpen}>
          {lead ?? tile}
          {text}
          {state}
          <IconChevronRight size={16} className="settings-row-chevron" aria-hidden />
        </UnstyledButton>
      ) : (
        <div className="settings-row-head">
          {lead ?? tile}
          {text}
          {state}
          {aside}
        </div>
      )}
      {expandable &&
        (lazy ? (
          <SettingsFold expanded={opened} id={bodyId} keep={kept}>
            <UnsavedSettingsContext value={relay}>
              <div className="settings-row-body">{children}</div>
            </UnsavedSettingsContext>
          </SettingsFold>
        ) : (
          <Collapse expanded={opened} id={bodyId}>
            <div className="settings-row-body">{children}</div>
          </Collapse>
        ))}
    </div>
  )
}
