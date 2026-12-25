import { Fragment, useRef, useState, type ReactNode } from 'react'
import { ActionIcon, Text, TextInput } from '@mantine/core'
import { IconHelp } from '../lib/icons'
import { Trans, useLingui } from '@lingui/react/macro'
import { NamingTokenModal } from './NamingTokenModal'
import { MetaList } from './ui/MetaList'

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
  /** Further results on the example's line, each under its own label (untitled, one-shot). */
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
    <div>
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
          {example ? (
            <MetaList
              inline
              items={[
                <Trans key="example">Example: {example}</Trans>,
                ...(examples ?? []).map((item) => (
                  <Fragment key={item.label}>
                    {item.label}: {item.value}
                  </Fragment>
                )),
              ]}
            />
          ) : (
            '\u00a0'
          )}
        </Text>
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
    </div>
  )
}
