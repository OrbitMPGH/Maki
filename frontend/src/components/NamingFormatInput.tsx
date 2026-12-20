import { useRef, useState, type ReactNode } from 'react'
import { ActionIcon, Stack, Text, TextInput } from '@mantine/core'
import { IconHelp } from '../lib/icons'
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
        onChange={(e) => onChange(e.currentTarget.value)} onBlur={onCommit} rightSectionPointerEvents="all"
        rightSection={ <ActionIcon variant="light" aria-label={t`${label} tokens`} onClick={() => setPickerOpen(true)}><IconHelp size={16} /></ActionIcon>}
      />
      {(example || examplePending) && !error && (<Text size="sm" c="var(--ink-3)" mt={4}>{example ? <Trans>Example: {example}</Trans> : '\u00a0'}</Text>)}
      {examples && examples.length > 0 && !error && (
        <Stack gap={2} mt={4}>{examples.map((item) => (<Text key={item.label} size="sm" c="var(--ink-3)"> {item.label}: {item.value} </Text>))}</Stack>
      )}
      <NamingTokenModal opened={pickerOpen} mode={mode} onClose={() => { setPickerOpen(false); onCommit() }} format={value} onChange={onChange} />
    </>
  )
}
