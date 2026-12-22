import { useRef, useState, type ReactNode } from 'react'
import { ActionIcon, Stack, Text, TextInput } from '@mantine/core'
import { IconHelp } from '../lib/icons'
import { Trans, useLingui } from '@lingui/react/macro'
import { NamingTokenModal } from './NamingTokenModal'

/**
 * A naming format field with Sonarr's "?" token picker beside it. The value is controlled by the
 * caller, which is what saves it — this only edits the string and inserts tokens at the caret.
 */
export function NamingFormatInput({
  label,
  labelExtra,
  description,
  placeholder,
  value,
  example,
  examplePending,
  examples,
  error,
  mode = 'file',
  onChange,
  onCommit,
}: {
  label: string
  /** Optional inline element rendered beside the label, such as a New pill. */
  labelExtra?: ReactNode
  description?: string
  placeholder?: string
  value: string
  /** Rendered result from the server preview, shown under the field. */
  example?: string
  /** The preview is still on its way: the example's line is held blank so the fields below stay put. */
  examplePending?: boolean
  /** Multiple labelled preview examples (e.g. titled, untitled, one-shot). */
  examples?: { label: string; value: string }[]
  error?: string
  mode?: 'file' | 'display'
  onChange: (value: string) => void
  /** Called when the field loses focus, so a save happens once rather than per keystroke. */
  onCommit: () => void
}) {
  const [pickerOpen, setPickerOpen] = useState(false)
  const input = useRef<HTMLInputElement>(null)
  const { t } = useLingui()

  return (
    <>
      <TextInput
        ref={input}
        label={
          labelExtra ? (
            <>
              {label}
              {labelExtra}
            </>
          ) : (
            label
          )
        }
        description={description}
        placeholder={placeholder}
        value={value}
        error={error}
        spellCheck={false}
        styles={{ input: { fontFamily: 'var(--mantine-font-family-monospace)' } }}
        onChange={(e) => onChange(e.currentTarget.value)}
        onBlur={onCommit}
        // Mantine leaves a rightSection non-interactive unless told otherwise, which makes the
        // button look clickable and do nothing.
        rightSectionPointerEvents="all"
        rightSection={
          <ActionIcon
            variant="light"
            aria-label={t`${label} tokens`}
            onClick={() => setPickerOpen(true)}
          >
            <IconHelp size={16} />
          </ActionIcon>
        }
      />
      {(example || examplePending) && !error && (
        <Text size="sm" c="var(--ink-3)" mt={4}>
          {example ? <Trans>Example: {example}</Trans> : '\u00a0'}
        </Text>
      )}
      {examples && examples.length > 0 && !error && (
        <Stack gap={2} mt={4}>
          {examples.map((item) => (
            <Text key={item.label} size="sm" c="var(--ink-3)">
              {item.label}: {item.value}
            </Text>
          ))}
        </Stack>
      )}

      <NamingTokenModal
        opened={pickerOpen}
        mode={mode}
        // Closing the picker is what commits tokens inserted through it: the field was already
        // blurred when the button was clicked, so nothing else would fire onCommit afterwards.
        onClose={() => {
          setPickerOpen(false)
          onCommit()
        }}
        format={value}
        onChange={onChange}
      />
    </>
  )
}
