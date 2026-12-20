import { useState } from 'react'
import { NumberInput, type NumberInputProps } from '@mantine/core'

type Props = Omit<NumberInputProps, 'value' | 'defaultValue' | 'onChange' | 'clampBehavior'> &  {
  value: number; onChange: (value: number) => void; settle?: (value: number) => number;
}

export function SettingsNumberInput({ value, onChange, min, max, settle, onBlur, ...rest }: Props) {
  const [draft, setDraft] = useState<number | string>(value)
  const [seen, setSeen] = useState(value)
  if (value !== seen) {
    setSeen(value)
    if (draft !== value) setDraft(value)
  }
  const clamp = (n: number) => Math.min(max ?? Infinity, Math.max(min ?? -Infinity, n))
  return (
    <NumberInput
      allowDecimal={false} {...rest} classNames={{ wrapper: 'settings-number-field' }} min={min} max={max} clampBehavior="blur" value={draft}
      onChange={(next) => {
        setDraft(next)
        if (typeof next === 'number' && clamp(next) === next) onChange(next)
      }}
      onBlur={(event) => {
        const settled = typeof draft === 'number' ? (settle?.(clamp(draft)) ?? clamp(draft)) : value
        setDraft(settled)
        if (settled !== value) onChange(settled)
        onBlur?.(event)
      }}
    />
  )
}
