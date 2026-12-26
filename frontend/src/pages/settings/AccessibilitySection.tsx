import { SegmentedControl, Switch } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { SettingsSection } from './SettingsSection'
import { SettingRow } from '../../components/settings/SettingRow'
import { SettingsRows } from '../../components/settings/SettingsRow'
import { useInstantSave } from '../../components/settings/useInstantSave'
import { A11Y_DEFAULTS, TEXT_SCALES, useA11yPrefs, setA11yPref, type A11yPrefs } from '../../lib/a11yPrefs'
import { formatPercent } from '../../format'

/** One stored choice as a row: saved on the spot, with Reset while it is not the default. */
function usePrefRow<K extends keyof A11yPrefs>(key: K) {
  const { value, change, cue } = useInstantSave<A11yPrefs[K]>({
    value: useA11yPrefs()[key],
    save: (next) => setA11yPref(key, next),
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
  pref: K
  label: string
  data: { value: A11yPrefs[K] & string; label: string }[]
}

function Choice<K extends 'contrast' | 'palette' | 'transparency' | 'toastTiming'>({ id, pref, label, data }: ChoiceProps<K>) {
  const { value, change, row } = usePrefRow(pref)
  return (
    <SettingRow
      settingId={id}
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
  const { value, change, row } = usePrefRow('textScale')
  return (
    <SettingRow
      settingId="text-size"
      label={t`Text size`}
      control={
        <SegmentedControl
          data={TEXT_SCALES.map((scale) => ({ value: String(scale), label: formatPercent(scale / 100) }))}
          value={String(value)}
          onChange={(next) => change(Number(next) as A11yPrefs['textScale'])}
        />
      }
      {...row}
    />
  )
}

/**
 * App-wide accessibility choices, kept on this device beside Appearance. Each one is a data
 * attribute on the root (lib/a11yPrefs.ts); this card only reads and writes the stored record.
 * Reduce motion lives with the other motion switches in Appearance.
 */
export function AccessibilitySection() {
  const { t } = useLingui()
  const system = t`Match system`

  return (
    <SettingsSection
      id="accessibility"
      title={<Trans>Accessibility</Trans>}
      description={<Trans>Saved on this device only.</Trans>}
      panelProps={{ p: 0 }}
    >
      <SettingsRows>
        <TextSize />
        <Choice
          id="high-contrast"
          pref="contrast"
          label={t`High contrast`}
          data={[
            { value: 'system', label: system },
            { value: 'on', label: t`On` },
            { value: 'off', label: t`Off` },
          ]}
        />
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
        <Toggle id="larger-controls" pref="largeTargets" label={t`Larger controls`} />
        <Toggle id="underline-links" pref="underlineLinks" label={t`Underline links`} />
        <Toggle id="readable-font" pref="readableFont" label={t`Readable font`} />
        <Toggle id="text-spacing" pref="wideSpacing" label={t`Wider text spacing`} />
      </SettingsRows>
    </SettingsSection>
  )
}
