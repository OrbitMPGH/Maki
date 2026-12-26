import { useCallback, useContext, useEffect, useId, useLayoutEffect, useMemo, useRef, useState } from 'react'
import { createPortal } from 'react-dom'
import { MantineThemeProvider } from '@mantine/core'
import { Trans } from '@lingui/react/macro'
import { NewSettingPill } from '../../components/settings/NewSettingPill'
import { UnsavedSettingsContext } from '../../components/settings/SaveButton'
import { SaveCue, saveCueSays } from '../../components/settings/SaveCue'
import { SettingRow } from '../../components/settings/SettingRow'
import { SettingsFold } from '../../components/settings/SettingsFold'
import { SettingsHelp } from '../../components/settings/SettingsHelp'
import {
  SettingsDrillHostContext,
  SettingsPaneContext,
  SettingsPlaceContext,
  type SettingsGroupApi,
  type SettingsPlaceInfo,
} from '../../components/settings/settingsPlace'
import { useSettingsTarget } from '../../components/settings/settingsTarget'
import { DrillBack } from '../../components/ui/DrillPanel'
import { focusIsLoose } from '../../components/ui/drillMotion'
import { pageTopEdge } from '../../lib/pageEdges'
import { pageScroller } from '../../lib/pageScroll'
import { NewSettingsContext } from './newSettings'
import { SETTINGS_FIELDS, focusInside, useSectionSave } from './sectionSave'
import { SettingsPane } from './SettingsGroup'
import type { SettingsSectionProps } from './SettingsSection'

/** Passes on what the forms inside a card report, and knows itself whether any of them holds something unsaved. */
function useUnsavedInside() {
  const report = useContext(UnsavedSettingsContext)
  const ids = useRef(new Set<string>())
  const [unsaved, setUnsaved] = useState(false)
  const relay = useCallback(
    (id: string, dirty: boolean) => {
      if (dirty) ids.current.add(id)
      else ids.current.delete(id)
      setUnsaved(ids.current.size > 0)
      report?.(id, dirty)
    },
    [report],
  )
  return [unsaved, relay] as const
}

/** The new settings of a closed row: its own pill stands for those inside it. */
function useNewPill({ entry, owns }: SettingsPlaceInfo) {
  const isNew = useContext(NewSettingsContext)
  return <NewSettingPill id={isNew.has(entry) ? entry : ([...isNew].find(owns) ?? entry)} />
}

/**
 * A `SettingsSection` in a `SettingsGroup`. The card itself, with everything it remembers, stays among the
 * group's rows for as long as the tab is open; only what it shows moves: into the panel (`rows`), onto a page
 * (`page`) or under its row (`fold`). A page or fold is drawn on its first opening and then only hidden.
 */
export function PlacedSection({
  place,
  group,
  ...props
}: SettingsSectionProps & { place: SettingsPlaceInfo; group: SettingsGroupApi }) {
  const { id, title, description, actions, status, cue, icon, summary, hint, panelProps, children } = props
  const { as, entry } = place
  const { show, hide, closeFor, register, forget } = group
  const key = useId()
  const titleId = `setting-${id}-title`
  const { unsaved, savedMark, saveControls } = useSectionSave(props)
  const [unsavedInside, relay] = useUnsavedInside()
  const root = useRef<HTMLDivElement>(null)
  const pill = useNewPill(place)

  const onPage = group.current === key
  const [folded, setFolded] = useState(true)
  const open = as === 'page' ? onPage : !folded
  const [openedOnce, setOpenedOnce] = useState(false)
  if (open && !openedOnce) setOpenedOnce(true)

  useSettingsTarget((target) => {
    if (!place.owns(target)) return false
    if (as === 'page') show(key)
    else {
      closeFor(entry)
      if (as === 'fold') setFolded(false)
    }
    return true
  })

  // Back walks a drill on the page before it closes the page.
  const [inner, setInner] = useState<{ drill: string; depth: number; back: () => void } | null>(null)
  const pane = useMemo(
    () => ({
      report: (drill: string, depth: number, back: () => void) =>
        setInner((last) => (depth > 0 ? { drill, depth, back } : last?.drill === drill ? null : last)),
    }),
    [],
  )
  useLayoutEffect(() => {
    if (as === 'page') register(key, { entry, steps: inner?.depth ?? 0, back: inner?.back })
  }, [as, register, key, entry, inner])
  useLayoutEffect(() => () => forget(key), [forget, key])

  const rowRef = useRef<HTMLButtonElement>(null)
  const backRef = useRef<HTMLButtonElement>(null)
  const wasOnPage = useRef(false)
  useEffect(() => {
    if (wasOnPage.current === onPage) return
    wasOnPage.current = onPage
    if (onPage) {
      backRef.current?.focus({ preventScroll: true })
      return
    }
    // Back to the row, unless something else on the page has the focus by now. The page's own Back button keeps
    // it for a moment after the page is gone.
    if (focusIsLoose()) rowRef.current?.focus({ preventScroll: true })
  }, [onPage])

  const said = cue && saveCueSays(cue) && <SaveCue cue={cue} onActed={() => focusInside(root.current)} />
  const body = (
    <SettingsPlaceContext value={null}>
      <UnsavedSettingsContext value={relay}>
        <MantineThemeProvider theme={SETTINGS_FIELDS}>
          {panelProps?.p === 0 ? children : <div className="settings-rows-block">{children}</div>}
        </MantineThemeProvider>
      </UnsavedSettingsContext>
    </SettingsPlaceContext>
  )
  const help = description && <SettingsHelp>{description}</SettingsHelp>

  const saveLine = saveControls || savedMark

  // What is being typed in stays in sight, and where it is, when the Save arrives above or below it.
  const line = useRef<HTMLDivElement>(null)
  const waitsForSave = Boolean(saveControls)
  useLayoutEffect(() => {
    const at = document.activeElement
    const bar = line.current
    if (!waitsForSave || !bar || !at || bar.contains(at) || !root.current?.contains(at)) return
    if (as === 'fold') {
      if (at.getBoundingClientRect().bottom > bar.getBoundingClientRect().top) at.scrollIntoView({ block: 'nearest' })
    } else if (bar.getBoundingClientRect().top > pageTopEdge(bar)) {
      ;(pageScroller() ?? window).scrollBy(0, bar.offsetHeight)
    }
  }, [waitsForSave, as])
  const host = useMemo(() => ({ place, saveLine }), [place, saveLine])

  if (as === 'rows') {
    return (
      <div ref={root} className="settings-section">
        {group.heading &&
          createPortal(
            <>
              {said}
              {status && <span className="settings-section-status">{status}</span>}
              {actions}
            </>,
            group.heading,
          )}
        {saveLine && (
          <div ref={line} className="settings-place-strip">
            {saveLine}
          </div>
        )}
        <SettingsDrillHostContext value={host}>{body}</SettingsDrillHostContext>
      </div>
    )
  }

  const waits = !open && (unsaved || unsavedInside)
  const row = (
    <SettingRow
      ref={rowRef}
      icon={icon}
      label={
        <>
          {title}
          {pill}
        </>
      }
      hint={hint}
      value={
        <>
          {status && <span className="settings-section-status">{status}</span>}
          {waits ? (
            <span className="save-control-hint">
              <Trans>Not saved</Trans>
            </span>
          ) : (
            summary && <span>{summary}</span>
          )}
        </>
      }
      onOpen={as === 'page' ? () => show(key) : () => setFolded(open)}
      expanded={as === 'fold' ? open : undefined}
      opens={`${key}-body`}
    />
  )

  if (as === 'fold') {
    return (
      <>
        {row}
        <SettingsFold expanded={open} id={`${key}-body`}>
          <div ref={root} className="settings-section settings-fold-body">
            {(help || actions || said) && (
              <div className="settings-fold-top">
                {help}
                {(actions || said) && (
                  <div className="settings-page-actions">
                    {said}
                    {actions}
                  </div>
                )}
              </div>
            )}
            {body}
            {saveLine && (
              <div ref={line} className="settings-fold-foot above-bottom-edge">
                {saveLine}
              </div>
            )}
          </div>
        </SettingsFold>
      </>
    )
  }

  return (
    <>
      {row}
      {(open || openedOnce) && (
        <SettingsPane paneKey={key} id={`setting-${entry}`}>
          <div ref={root} className="settings-section" role="group" aria-labelledby={titleId}>
            <div className="settings-page-head" data-dirty={unsaved || undefined}>
              <DrillBack ref={backRef} title={<span id={titleId}>{title}</span>} onBack={() => hide(key)} />
              {(savedMark || said || status || actions || saveControls) && (
                <div className="settings-page-actions">
                  {savedMark}
                  {said}
                  {status && <span className="settings-section-status">{status}</span>}
                  {actions}
                  {saveControls}
                </div>
              )}
            </div>
            {help && <div className="settings-page-help">{help}</div>}
            <SettingsPaneContext value={pane}>{body}</SettingsPaneContext>
          </div>
        </SettingsPane>
      )}
    </>
  )
}
