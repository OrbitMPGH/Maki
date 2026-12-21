import { ActionIcon, Button, Loader, Textarea, TextInput, Tooltip } from '@mantine/core'
import { useMediaQuery } from '@mantine/hooks'
import { Trans, useLingui } from '@lingui/react/macro'
import type { KeyboardEvent } from 'react'
import { IconSearch, IconX } from '../lib/icons'

export type SearchMode = 'smart' | 'describe' | 'title'

/**
 * The catalogue's search box: one field with the Smart / Describe / Title selector set into its
 * trailing end. The selector keeps its place and height in every mode; Describe grows the field
 * downward into a text area with Find series inside the same border, since it runs on submit
 * rather than as you type.
 */
export function CatalogueSearchField({
  mode,
  onModeChange,
  value,
  onChange,
  onClear,
  showClear,
  onSubmit,
  canSubmit,
  pending,
  placeholder,
}: {
  mode: SearchMode
  onModeChange: (mode: SearchMode) => void
  value: string
  onChange: (value: string) => void
  onClear: () => void
  /** Describe keeps a clear button while a submitted search is showing, even with the box emptied. */
  showClear: boolean
  onSubmit: () => void
  canSubmit: boolean
  /** A Describe search is in flight. */
  pending: boolean
  placeholder?: string
}) {
  const { t } = useLingui()
  const describe = mode === 'describe'
  // A tap would open the tip over the field on a phone, so the tips are for pointers only.
  const canHover = useMediaQuery('(hover: hover)') ?? true

  const modes: { value: SearchMode; label: string; tip: string }[] = [
    {
      value: 'smart',
      label: t`Smart`,
      tip: t`Matches by synopsis and themes. Falls back to title search without a recommendation index.`,
    },
    { value: 'describe', label: t`Describe`, tip: t`Long-form search for multi-part plots, vibes, and "no X" exclusions.` },
    { value: 'title', label: t`Title`, tip: t`Plain title search. Matches from just two characters.` },
  ]

  const onKeyDown = (e: KeyboardEvent<HTMLTextAreaElement>) => {
    if (e.key !== 'Enter' || e.shiftKey || e.nativeEvent.isComposing) return
    e.preventDefault()
    if (canSubmit) onSubmit()
  }

  const inputClassNames = { root: 'catalogue-search-text', input: 'catalogue-search-input' }

  return (
    <div className="catalogue-search" data-mode={mode}>
      <div className="catalogue-search-main">
        <IconSearch size={18} className="catalogue-search-icon" aria-hidden />
        {describe ? (
          <Textarea
            variant="unstyled"
            classNames={inputClassNames}
            aria-label={t`Describe the series you are looking for`}
            value={value}
            onChange={(e) => onChange(e.currentTarget.value)}
            onKeyDown={onKeyDown}
            enterKeyHint="search"
            placeholder={t`Describe the premise, the character arc, the tone, and what to leave out`}
            autosize
            minRows={2}
            maxRows={6}
          />
        ) : (
          <TextInput
            variant="unstyled"
            classNames={inputClassNames}
            type="text"
            autoComplete="off"
            enterKeyHint="search"
            aria-label={t`Search the catalogue`}
            value={value}
            onChange={(e) => onChange(e.currentTarget.value)}
            placeholder={placeholder ?? t`Search by title, description, or author:"Junji Ito"`}
          />
        )}
        {showClear && (
          <ActionIcon
            className="catalogue-search-clear"
            variant="subtle"
            color="var(--neutral)"
            size={30}
            aria-label={describe ? t`Clear description` : t`Clear search`}
            onClick={onClear}
          >
            <IconX size={16} />
          </ActionIcon>
        )}
        <Tooltip.Group openDelay={300}>
          <div className="catalogue-search-modes" role="group" aria-label={t`Search mode`}>
            {modes.map((m) => (
              <Tooltip key={m.value} label={m.tip} withArrow multiline w={240} disabled={!canHover}>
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
        </Tooltip.Group>
      </div>
      {describe && (
        <div className="catalogue-search-foot">
          <span className="catalogue-search-hint">
            <Trans>
              <kbd>Enter</kbd> to search, <kbd>Shift</kbd> + <kbd>Enter</kbd> for a new line
            </Trans>
          </span>
          <Button
            size="xs"
            variant={pending ? 'light' : 'filled'}
            leftSection={pending ? <Loader size={12} color="currentColor" /> : <IconSearch size={16} />}
            disabled={!pending && !canSubmit}
            onClick={() => {
              if (!pending) onSubmit()
            }}
          >
            {pending ? <Trans>Searching</Trans> : <Trans>Find series</Trans>}
          </Button>
        </div>
      )}
      {pending && <span className="catalogue-search-progress" aria-hidden />}
    </div>
  )
}
