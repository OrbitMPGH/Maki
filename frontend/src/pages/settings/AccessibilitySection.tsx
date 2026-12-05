import { useState } from 'react'
import { Input, SegmentedControl, Stack, Switch } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { SettingsSection } from './SettingsSection'
import { TEXT_SCALES, useA11yPrefs, setA11yPref, type A11yPrefs } from '../../lib/a11yPrefs'
import { formatPercent } from '../../format'

interface ChoiceProps<V extends string> {
  /** Registry id; the wrapper carries the `setting-{id}` anchor the palette jumps to. */
  id: string
  label: string
  value: V
  data: { value: V; label: string }[]
  onChange: (value: V) => void
}

function Choice<V extends string>({ id, label, value, data, onChange }: ChoiceProps<V>) {
  return (
    <div id={`setting-${id}`}>
      <Input.Wrapper label={label}>
        <SegmentedControl
          mt={4}
          className="a11y-choice"
          aria-label={label}
          data={data}
          value={value}
          onChange={(next) => onChange(next as V)}
        />
      </Input.Wrapper>
    </div>
  )
}

/**
 * App-wide accessibility choices, kept on this device beside Appearance. Each one is a data
 * attribute on the root (lib/a11yPrefs.ts); this card only reads and writes the stored record.
 * Reduce motion lives with the other motion switches in Appearance.
 */
export function AccessibilitySection() {
  const { t } = useLingui()
  const prefs = useA11yPrefs()
  const [savedAt, setSavedAt] = useState(0)
  const system = t`Match system`

  const updatePref = <K extends keyof A11yPrefs>(key: K, value: A11yPrefs[K]) => {
    setA11yPref(key, value)
    setSavedAt(Date.now())
  }

  const toggle = (id: string, key: 'largeTargets' | 'underlineLinks' | 'readableFont' | 'wideSpacing', label: string) => (
    <div id={`setting-${id}`}>
      <Switch checked={prefs[key]} onChange={(e) => updatePref(key, e.currentTarget.checked)} label={label} />
    </div>
  )

  return (
    <SettingsSection
      id="accessibility"
      title={<Trans>Accessibility</Trans>}
      description={<Trans>Saved on this device only.</Trans>}
      savedAt={savedAt}
    >
      <Stack gap="md">
        <Choice
          id="text-size"
          label={t`Text size`}
          value={String(prefs.textScale)}
          data={TEXT_SCALES.map((scale) => ({ value: String(scale), label: formatPercent(scale / 100) }))}
          onChange={(value) => updatePref('textScale', Number(value) as A11yPrefs['textScale'])}
        />
        <Choice
          id="high-contrast"
          label={t`High contrast`}
          value={prefs.contrast}
          data={[
            { value: 'system', label: system },
            { value: 'on', label: t`On` },
            { value: 'off', label: t`Off` },
          ]}
          onChange={(value) => updatePref('contrast', value)}
        />
        <Choice
          id="colour-palette"
          label={t`Colour-blind palette`}
          value={prefs.palette}
          data={[
            { value: 'standard', label: t`Off` },
            { value: 'redgreen', label: t`Red-green` },
            { value: 'blueyellow', label: t`Blue-yellow` },
          ]}
          onChange={(value) => updatePref('palette', value)}
        />
        <Choice
          id="reduce-transparency"
          label={t`Reduce transparency`}
          value={prefs.transparency}
          data={[
            { value: 'system', label: system },
            { value: 'reduce', label: t`Always` },
          ]}
          onChange={(value) => updatePref('transparency', value)}
        />
        <Choice
          id="notification-timing"
          label={t`Notification timing`}
          value={prefs.toastTiming}
          data={[
            { value: 'standard', label: t`Standard` },
            { value: 'longer', label: t`Longer` },
            { value: 'persist', label: t`Until dismissed` },
          ]}
          onChange={(value) => updatePref('toastTiming', value)}
        />
        <Stack gap="sm">
          {toggle('larger-controls', 'largeTargets', t`Larger controls`)}
          {toggle('underline-links', 'underlineLinks', t`Underline links`)}
          {toggle('readable-font', 'readableFont', t`Readable font`)}
          {toggle('text-spacing', 'wideSpacing', t`Wider text spacing`)}
        </Stack>
      </Stack>
    </SettingsSection>
  )
}
