import { ActionIcon, Textarea } from '@mantine/core'
import { useMediaQuery } from '@mantine/hooks'
import { useLingui } from '@lingui/react/macro'
import type { KeyboardEvent } from 'react'
import { IconSearch, IconX } from '../lib/icons'
import { Tooltip } from './ui/Tooltip'

export type SearchMode = 'smart' | 'title'

/**
 * The catalogue's search box: one field with the Smart / Title selector set into its trailing end.
 * It starts one line tall and grows with the text, so a title and a paragraph go in the same place.
 */
export function CatalogueSearchField({
  mode,
  onModeChange,
  value,
  onChange,
  onClear,
  onSubmit,
  pending,
  placeholder,
}: {
  mode: SearchMode
  onModeChange: (mode: SearchMode) => void
  value: string
  onChange: (value: string) => void
  onClear: () => void
  /** Enter, which skips the wait for typing to stop. */
  onSubmit: () => void
  /** The matches on screen are still being put in their final order. */
  pending: boolean
  placeholder?: string
}) {
  const { t } = useLingui()
  // The selector is the field's first row on a phone, so it also comes first for the keyboard there.
  const phone = useMediaQuery('(max-width: 47.9375em)', false, { getInitialValueInEffect: false })

  const modes: { value: SearchMode; label: string; tip: string }[] = [
    {
      value: 'smart',
      label: t`Smart`,
      tip: t`Finds a title, a creator, or a story you describe, and reads a pasted series link. Write "no magic" to rank magic lower.`,
    },
    { value: 'title', label: t`Title`, tip: t`Plain title search. Matches from just two characters.` },
  ]

  const onKeyDown = (e: KeyboardEvent<HTMLTextAreaElement>) => {
    // Enter while an input method is composing picks a candidate (Safari reports keyCode 229).
    if (e.key !== 'Enter' || e.shiftKey || e.nativeEvent.isComposing || e.keyCode === 229) return
    e.preventDefault()
    onSubmit()
  }

  const modeSelector = (
    <div className="catalogue-search-modes" role="group" aria-label={t`Search mode`}>
      {modes.map((m) => (
        <Tooltip key={m.value} label={m.tip} maw={240} openDelay={200}>
          <button
            type="button"
            className="catalogue-search-mode-option"
            data-active={mode === m.value || undefined}
            aria-pressed={mode === m.value}
            onClick={() => onModeChange(m.value)}
          >
            {m.label}
          </button>
        </Tooltip>
      ))}
    </div>
  )

  return (
    <div className="catalogue-search">
      <div className="catalogue-search-main">
        {phone && modeSelector}
        <IconSearch size={18} className="catalogue-search-icon" aria-hidden />
        <Textarea
          variant="unstyled"
          classNames={{ root: 'catalogue-search-text', input: 'catalogue-search-input' }}
          autoComplete="off"
          enterKeyHint="search"
          aria-label={t`Search the catalogue`}
          value={value}
          onChange={(e) => onChange(e.currentTarget.value)}
          onKeyDown={onKeyDown}
          placeholder={placeholder ?? t`Search by title or creator, or describe a story`}
          autosize
          minRows={1}
          maxRows={6}
        />
        {value.length > 0 && (
          <ActionIcon
            className="catalogue-search-clear"
            variant="subtle"
            color="var(--neutral)"
            size={30}
            aria-label={t`Clear search`}
            onClick={onClear}
          >
            <IconX size={16} />
          </ActionIcon>
        )}
        {!phone && modeSelector}
      </div>
      {pending && <span className="catalogue-search-progress" aria-hidden />}
    </div>
  )
}
