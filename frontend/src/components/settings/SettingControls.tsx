import '../../styles/settings.css'
import { ActionIcon, Select, type ComboboxItem, type SelectProps } from '@mantine/core'
import { useLingui } from '@lingui/react/macro'
import { IconMinus, IconPlus } from '../../lib/icons'
import { useCutTip } from './useCutTip'

/** Controls made for the end of a `SettingRow`. A switch, a segmented control and a number field go there as they are. */

/** A choice from a list. One is always picked, and a value too long for the row reads in full in a tooltip. */
export function SettingSelect({
  data,
  value,
  onChange,
  ...rest
}: Omit<SelectProps, 'data' | 'value' | 'onChange' | 'label' | 'description'> & {
  data: ComboboxItem[]
  value: string | null
  onChange: (value: string) => void
}) {
  const ref = useCutTip<HTMLInputElement>(data.find((o) => o.value === value)?.label)
  return (
    <Select
      ref={ref}
      size="sm"
      allowDeselect={false}
      data={data}
      value={value}
      onChange={(next) => next !== null && onChange(next)}
      {...rest}
    />
  )
}

/** The pause after the last press before a stepper saves: pass it to `useInstantSave` as `settleMs`. */
export const STEPPER_SETTLE_MS = 600

/** A small number changed in place with minus and plus. A number someone would rather type is a `SettingsNumberInput`. */
export function SettingStepper({
  value,
  onChange,
  min,
  max,
  step = 1,
  format,
  disabled,
  ...attrs
}: {
  value: number
  onChange: (value: number) => void
  min: number
  max: number
  step?: number
  /** Words around the number: "3 days". */
  format?: (value: number) => string
  disabled?: boolean
  /** Filled in by the row. */
  id?: string
  'aria-labelledby'?: string
}) {
  const { t } = useLingui()
  // aria-disabled, not disabled: a button that disables itself at the limit would drop keyboard focus.
  const button = (label: string, next: number, Icon: typeof IconMinus) => {
    const blocked = disabled || next === value
    return (
      <ActionIcon
        variant="default"
        size="input-xs"
        aria-label={label}
        disabled={disabled}
        data-disabled={blocked || undefined}
        aria-disabled={blocked || undefined}
        onClick={() => !blocked && onChange(next)}
      >
        <Icon size={16} aria-hidden />
      </ActionIcon>
    )
  }
  return (
    <ActionIcon.Group className="setting-stepper" {...attrs}>
      {button(t`Decrease`, Math.max(min, value - step), IconMinus)}
      <ActionIcon.GroupSection
        variant="default"
        size="input-xs"
        className="setting-stepper-value tnum"
        aria-live="polite"
        data-disabled={disabled || undefined}
      >
        {format ? format(value) : value}
      </ActionIcon.GroupSection>
      {button(t`Increase`, Math.min(max, value + step), IconPlus)}
    </ActionIcon.Group>
  )
}
