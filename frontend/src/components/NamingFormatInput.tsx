import { onVal } from '@/lib/events'
import { Muted } from '@/components/ui/Text'
import { useRef, useState, type ReactNode } from 'react'
import { ActionIcon, Stack, TextInput } from '@mantine/core'
import { IconHelp } from '@/lib/icons'
import { Trans, useLingui } from '@lingui/react/macro'
import { NamingTokenModal } from './NamingTokenModal'

export function NamingFormatInput({ label, labelExtra, description, placeholder, value, example, examplePending, examples, error, mode = 'file', onChange, onCommit }:  {
  label: string; labelExtra?: ReactNode; description?: string; placeholder?: string; value: string; example?: string;
  examplePending?: boolean; examples?: { label: string; value: string }[]; error?: string; mode?: 'file' | 'display';
  onChange: (value: string) => void; onCommit: () => void;
}) {
  const [pickerOpen, setPickerOpen] = useState(false)
  const input = useRef<HTMLInputElement>(null)
  const { t } = useLingui()
  return (
    <>
      <TextInput
        ref={input} label={ labelExtra ? (<> {label} {labelExtra} </>) : (label) } description={description} placeholder={placeholder} value={value}
        error={error} spellCheck={false} styles={{ input: { fontFamily: 'var(--mantine-font-family-monospace)' } }}
        onChange={onVal(onChange)} onBlur={onCommit} rightSectionPointerEvents="all"
        rightSection={ <ActionIcon variant="light" aria-label={t`${label} tokens`} onClick={() => setPickerOpen(true)}><IconHelp /></ActionIcon>}
      />
      {(example || examplePending) && !error && (<Muted mt={4}>{example ? <Trans>Example: {example}</Trans> : '\u00a0'}</Muted>)}
      {examples && examples.length > 0 && !error && (
        <Stack gap={2} mt={4}>{examples.map((item) => (<Muted key={item.label}> {item.label}: {item.value} </Muted>))}</Stack>
      )}
      <NamingTokenModal opened={pickerOpen} mode={mode} onClose={() => { setPickerOpen(false); onCommit() }} format={value} onChange={onChange} />
    </>
  )
}
