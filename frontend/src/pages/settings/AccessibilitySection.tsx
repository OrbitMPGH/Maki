import { useRef, type ComponentType } from 'react'
import { SegmentedControl, Switch } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { SettingsSection } from './SettingsSection'
import { useNewControlMark } from './newSettings'
import { colourSummary, controlsSummary, fontSummary } from './preferenceSummaries'
import { SettingRow } from '../../components/settings/SettingRow'
import { SettingsRows } from '../../components/settings/SettingsRow'
import { SettingsRowsDrill, SettingsRowsDrillPage } from '../../components/settings/SettingsRowsDrill'
import { useInstantSave } from '../../components/settings/useInstantSave'
import { A11Y_DEFAULTS, TEXT_SCALES, useA11yPrefs, setA11yPref, type A11yPrefs } from '../../lib/a11yPrefs'
import { formatPercent } from '../../format'
import { useDrillPages } from '../../components/ui/DrillPanel'
import { IconFileText, IconHandTap, IconPalette, IconSquareHalf, IconZoomIn } from '../../lib/icons'
import { pageScroller } from '../../lib/pageScroll'

/** One stored choice as a row: saved on the spot, with Reset while it is not the default. */
function usePrefRow<K extends keyof A11yPrefs>(key: K, beforeSave?: () => void) {
  const { value, change, cue } = useInstantSave<A11yPrefs[K]>({
    value: useA11yPrefs()[key],
    save: (next) => {
      beforeSave?.()
      setA11yPref(key, next)
    },
  })
  return {
    value,
    change,
    row: { cue, changed: value !== A11Y_DEFAULTS[key], onReset: () => change(A11Y_DEFAULTS[key]) },
  }
}

interface ChoiceProps<K extends keyof A11yPrefs> {
  /** Registry id; the row carries the `setting-{id}` anchor the palette jumps to. */
  id: string
  icon?: ComponentType<{ size?: number }>
  pref: K
  label: string
  data: { value: A11yPrefs[K] & string; label: string }[]
}

function Choice<K extends 'contrast' | 'palette' | 'transparency' | 'toastTiming'>({ id, icon, pref, label, data }: ChoiceProps<K>) {
  const { value, change, row } = usePrefRow(pref)
  return (
    <SettingRow
      settingId={id}
      icon={icon}
      label={label}
      control={<SegmentedControl data={data} value={value} onChange={(next) => change(next as A11yPrefs[K])} />}
      {...row}
    />
  )
}

function Toggle({
  id,
  pref,
  label,
}: {
  id: string
  pref: 'largeTargets' | 'underlineLinks' | 'readableFont' | 'wideSpacing'
  label: string
}) {
  const { value, change, row } = usePrefRow(pref)
  return (
    <SettingRow
      settingId={id}
      label={label}
      control={<Switch checked={value} onChange={(e) => change(e.currentTarget.checked)} />}
      {...row}
    />
  )
}

function TextSize() {
  const { t } = useLingui()
  const at = useRef<HTMLDivElement>(null)
  // Everything above the control grows or shrinks at once, which would take it from under the finger.
  const { value, change, row } = usePrefRow('textScale', () => {
    const el = at.current
    if (!el) return
    const top = el.getBoundingClientRect().top
    requestAnimationFrame(() => (pageScroller() ?? window).scrollBy(0, el.getBoundingClientRect().top - top))
  })
  return (
    <SettingRow
      settingId="text-size"
      icon={IconZoomIn}
      label={t`Text size`}
      control={
        <SegmentedControl
          ref={at}
          data={TEXT_SCALES.map((scale) => ({ value: String(scale), label: formatPercent(scale / 100) }))}
          value={String(value)}
          onChange={(next) => change(Number(next) as A11yPrefs['textScale'])}
        />
      }
      {...row}
    />
  )
}

const PAGES = {
  font: ['readable-font', 'text-spacing'],
  colour: ['colour-palette', 'reduce-transparency'],
  controls: ['larger-controls', 'underline-links', 'notification-timing'],
} as const
type Page = keyof typeof PAGES
/** On the card itself, for whoever can't read the page well enough to look for them. */
const FIRST = ['text-size', 'high-contrast']
const PAGE_OF = Object.fromEntries(
  (Object.keys(PAGES) as Page[]).flatMap((page) => PAGES[page].map((id) => [id, page])),
) as Record<string, Page>

/**
 * App-wide accessibility choices, kept on this device beside Appearance. Each one is a data
 * attribute on the root (lib/a11yPrefs.ts); this card only reads and writes the stored record.
 * Reduce motion lives with the other motion switches in Appearance.
 */
export function AccessibilitySection() {
  const { t } = useLingui()
  const system = t`Match system`
  const prefs = useA11yPrefs()
  const pages = useDrillPages<'main' | Page>('main', { main: 'main', font: 'main', colour: 'main', controls: 'main' })
  const marks = {
    font: useNewControlMark(...PAGES.font),
    colour: useNewControlMark(...PAGES.colour),
    controls: useNewControlMark(...PAGES.controls),
  }

  return (
    <SettingsSection
      id="accessibility"
      title={<Trans>Accessibility</Trans>}
      description={<Trans>Saved on this device only.</Trans>}
      panelProps={{ p: 0 }}
    >
      <SettingsRowsDrill
        page={pages.page}
        depth={pages.depth}
        targets={FIRST}
        onTarget={pages.reset}
        targetPages={PAGE_OF}
        onTargetPage={pages.open}
      >
        {pages.page === 'main' && (
          <SettingsRows>
            <TextSize />
            <Choice
              id="high-contrast"
              icon={IconSquareHalf}
              pref="contrast"
              label={t`High contrast`}
              data={[
                { value: 'system', label: system },
                { value: 'on', label: t`On` },
                { value: 'off', label: t`Off` },
              ]}
            />
            <div className="settings-rows-group" {...marks.colour}>
              <SettingRow
                ref={pages.rowRef('colour')}
                icon={IconPalette}
                label={t`Colour and transparency`}
                hint={t`Colour-blind palette and see-through surfaces`}
                value={colourSummary(prefs)}
                onOpen={() => pages.open('colour')}
              />
            </div>
            <div className="settings-rows-group" {...marks.font}>
              <SettingRow
                ref={pages.rowRef('font')}
                icon={IconFileText}
                label={t`Font and spacing`}
                value={fontSummary(prefs)}
                onOpen={() => pages.open('font')}
              />
            </div>
            <div className="settings-rows-group" {...marks.controls}>
              <SettingRow
                ref={pages.rowRef('controls')}
                icon={IconHandTap}
                label={t`Controls`}
                hint={t`Larger controls, underlined links, how long popups stay`}
                value={controlsSummary(prefs)}
                onOpen={() => pages.open('controls')}
              />
            </div>
          </SettingsRows>
        )}
        {pages.page === 'font' && (
          <SettingsRowsDrillPage
            title={<Trans>Font and spacing</Trans>}
            backRef={pages.backRef}
            onBack={pages.back}
            {...marks.font}
          >
            <SettingsRows>
              <Toggle id="readable-font" pref="readableFont" label={t`Readable font`} />
              <Toggle id="text-spacing" pref="wideSpacing" label={t`Wider text spacing`} />
            </SettingsRows>
          </SettingsRowsDrillPage>
        )}
        {pages.page === 'colour' && (
          <SettingsRowsDrillPage
            title={<Trans>Colour and transparency</Trans>}
            backRef={pages.backRef}
            onBack={pages.back}
            {...marks.colour}
          >
            <SettingsRows>
              <Choice
                id="colour-palette"
                pref="palette"
                label={t`Colour-blind palette`}
                data={[
                  { value: 'standard', label: t`Off` },
                  { value: 'redgreen', label: t`Red-green` },
                  { value: 'blueyellow', label: t`Blue-yellow` },
                ]}
              />
              <Choice
                id="reduce-transparency"
                pref="transparency"
                label={t`Reduce transparency`}
                data={[
                  { value: 'system', label: system },
                  { value: 'reduce', label: t`Always` },
                ]}
              />
            </SettingsRows>
          </SettingsRowsDrillPage>
        )}
        {pages.page === 'controls' && (
          <SettingsRowsDrillPage
            title={<Trans>Controls</Trans>}
            backRef={pages.backRef}
            onBack={pages.back}
            {...marks.controls}
          >
            <SettingsRows>
              <Toggle id="larger-controls" pref="largeTargets" label={t`Larger controls`} />
              <Toggle id="underline-links" pref="underlineLinks" label={t`Underline links`} />
              <Choice
                id="notification-timing"
                pref="toastTiming"
                label={t`Notification timing`}
                data={[
                  { value: 'standard', label: t`Standard` },
                  { value: 'longer', label: t`Longer` },
                  { value: 'persist', label: t`Until dismissed` },
                ]}
              />
              <SettingRow label={t`Motion is under Look`} value={null} to="/settings?tab=preferences&s=reduce-motion" />
            </SettingsRows>
          </SettingsRowsDrillPage>
        )}
      </SettingsRowsDrill>
    </SettingsSection>
  )
}
