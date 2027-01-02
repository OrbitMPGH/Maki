import { Children, useId, useState, type ReactNode } from 'react'
import { Button, SegmentedControl, Skeleton, Stack, Text, VisuallyHidden, type ModalProps } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { IconCheck, IconHelpCircle, IconInfoCircle, IconTrash, type Icon } from '../../lib/icons'
import { ModalFooter, ModalHeading } from './ModalShell'
import { Modal } from './Modal'

export interface ConfirmChoice {
  value: 'keep' | 'delete'
  onChange: (value: 'keep' | 'delete') => void
  /** "Keep" and "Delete" by default. */
  keepLabel?: string
  deleteLabel?: string
}

/**
 * One line of a confirm's list. `goes` and `stays` say what happens; `choice` carries a Keep / Delete
 * switch and reads as `goes` once it is on Delete; `note` is a consequence that takes nothing away.
 *
 * A counted line passes its label as a function, so the number sits inside a translatable plural and the
 * line has words for the case without one. Use the same words in both, so the line wraps the same and
 * nothing moves when the number comes. `count` is `'counting'` while it is on its way (its place is held)
 * and undefined when it can't be had.
 */
export type ConfirmItem = {
  /** One sentence under the label. What can't be undone is said here, by the line it belongs to. */
  note?: ReactNode
} & (
  | { label: ReactNode; count?: undefined }
  | { label: (count: number | undefined) => ReactNode; count: number | 'counting' | undefined }
) &
  (
    | { effect: 'goes' | 'stays' }
    | { effect: 'note'; icon?: Icon }
    /** `icon` shows while it is kept; on Delete the line takes the trash can. */
    | { effect: 'choice'; icon?: Icon; choice: ConfirmChoice }
  )

const EFFECT_ICONS = { goes: IconTrash, stays: IconCheck, choice: IconHelpCircle, note: IconInfoCircle }

function ConfirmLine({ item, disabled }: { item: ConfirmItem; disabled?: boolean }) {
  const { t } = useLingui()
  const labelId = useId()
  const effect = item.effect === 'choice' && item.choice.value === 'delete' ? 'goes' : item.effect
  const LineIcon = ('icon' in item && effect === item.effect && item.icon) || EFFECT_ICONS[effect]
  const counting = item.count === 'counting'
  // Only a number that arrives in an open dialog fades in; one known from the start comes with the dialog.
  const [waited] = useState(counting)
  const spoken =
    effect === 'goes'
      ? t({ message: 'Goes', comment: 'Read out before a line of a confirm dialog: this is removed' })
      : effect === 'stays'
        ? t({ message: 'Stays', comment: 'Read out before a line of a confirm dialog: this is kept' })
        : effect === 'choice'
          ? t({ message: 'Your choice', comment: 'Read out before a line of a confirm dialog: keep it or delete it' })
          : null

  return (
    <li className="confirm-item" data-effect={effect} aria-busy={counting || undefined}>
      <LineIcon size={16} className="confirm-item-icon" aria-hidden />
      <div className="confirm-item-body">
        <div className="confirm-item-text">
          <div className="confirm-item-label">
            {spoken && <VisuallyHidden>{spoken} </VisuallyHidden>}
            {counting && <Skeleton className="confirm-item-counting" />}
            <span key={counting ? 'counting' : 'counted'} id={labelId} data-counted={(waited && !counting) || undefined}>
              {typeof item.label === 'function'
                ? item.label(typeof item.count === 'number' ? item.count : undefined)
                : item.label}
            </span>
          </div>
          {item.note && <div className="confirm-item-note">{item.note}</div>}
        </div>
        {item.effect === 'choice' && (
          <SegmentedControl
            size="xs"
            className="confirm-item-choice"
            aria-labelledby={labelId}
            value={item.choice.value}
            onChange={item.choice.onChange}
            disabled={disabled}
            data={[
              { value: 'keep', label: item.choice.keepLabel ?? t`Keep` },
              { value: 'delete', label: item.choice.deleteLabel ?? t`Delete` },
            ]}
          />
        )}
      </div>
    </li>
  )
}

/**
 * The one question before something that cannot be taken back: what is about to go, what follows
 * from it, and a danger-coloured button that names the action. Same shape as the Activity page's
 * "Clear queue" dialog, so every irreversible action in the app asks the same way.
 *
 * Policy: anything that cascades or cannot be recreated by typing a name again asks first (tags,
 * root folders, goals, rails, profiles, keys). A saved filter or preset is cheap to rebuild, so those
 * delete at once and offer an Undo toast instead.
 *
 * `description` is the one-line consequence under the title; `children` is the optional body for
 * anything longer (a list of what is affected, a field). Callers that pass only `children` keep working.
 *
 * A step with several consequences passes `items` instead of paragraphs: one line each for what goes,
 * what stays and what is up to you, in the caller's order, the worst loss first. One with a single
 * consequence keeps its sentence.
 *
 * `tone="default"` is for a step worth a second look that removes nothing (marking chapters watched,
 * relinking on a weak match): the tile and the button take the normal accent instead of red.
 *
 * Escape closes only this dialog, even when it was opened from another modal (see `confirmEscape`). On a
 * phone it is a sheet with the red button under the thumb, and Back means Cancel.
 */
export function ConfirmDialog({
  opened,
  onClose,
  title,
  description,
  media,
  context,
  items,
  children,
  status,
  alternative,
  confirmLabel,
  cancelLabel,
  onConfirm,
  loading,
  confirmDisabled,
  tone = 'danger',
  icon: TileIcon = IconTrash,
  zIndex,
  dirty,
}: {
  opened: boolean
  onClose: () => void
  title: ReactNode
  description?: ReactNode
  /** What it is about, in place of the tile: a `Thumb` or `SourceIcon`, 40 px wide. */
  media?: ReactNode
  /** One line under the title that places it, such as the series a source belongs to. Goes above `description`. */
  context?: ReactNode
  /** What goes, what stays and what is up to the reader, above `children`. */
  items?: ConfirmItem[]
  children?: ReactNode
  /** Left of the buttons in the footer, e.g. a count or what still has to be done. */
  status?: ReactNode
  /**
   * The gentler way out, at the left of the footer. `note` says in half a sentence how it differs. With a
   * `status` it follows that text, above the buttons.
   */
  alternative?: { label: ReactNode; note?: ReactNode; onClick: () => void; loading?: boolean }
  confirmLabel: ReactNode
  cancelLabel?: ReactNode
  onConfirm: () => void
  loading?: boolean
  /** Holds the button back, e.g. once the server refused the recycle bin and the body offers a permanent delete instead. */
  confirmDisabled?: boolean
  tone?: 'danger' | 'default'
  /** The tile's glyph; the trash can by default. */
  icon?: Icon
  /** Only for a dialog opened from a layer above the usual modals, such as the reader's notes. */
  zIndex?: ModalProps['zIndex']
  /** `false` when a field in it is only part of the question, so that leaving it asks nothing more. */
  dirty?: boolean
}) {
  const heading =
    context && description ? (
      <>
        <span className="confirm-context">{context}</span>
        {description}
      </>
    ) : (
      context || description
    )
  const noteId = useId()
  const alternativeButton = alternative && (
    <div className="confirm-alternative">
      <Button
        variant="default"
        loading={alternative.loading}
        disabled={loading}
        onClick={alternative.onClick}
        aria-describedby={alternative.note ? noteId : undefined}
      >
        {alternative.label}
      </Button>
      {alternative.note && <span id={noteId}>{alternative.note}</span>}
    </div>
  )

  return (
    <Modal
      opened={opened}
      onClose={onClose}
      confirm
      dirty={dirty}
      centered
      zIndex={zIndex}
      title={
        <span className="confirm-title" data-media={media ? '' : undefined}>
          {media ? (
            <span className="confirm-media" aria-hidden>
              {media}
            </span>
          ) : (
            <span className="confirm-tile" data-tone={tone} aria-hidden>
              <TileIcon size={16} />
            </span>
          )}
          <span className="confirm-title-text">
            <ModalHeading title={title} description={heading} />
          </span>
        </span>
      }
    >
      <Stack gap="sm">
        {items && items.length > 0 && (
          // The role keeps it a list in Safari, which drops the semantics with the bullets.
          <ul className="confirm-items" role="list">
            {items.map((item, i) => (
              <ConfirmLine key={i} item={item} disabled={loading || alternative?.loading} />
            ))}
          </ul>
        )}
        {/* `component="div"`: a caller that needs a form control (a NumberInput, say) alongside
            the confirmation copy can't nest one inside a `<p>`, which is what Text renders by
            default. */}
        {Children.toArray(children).length > 0 && <Text size="sm" component="div">{children}</Text>}
        <ModalFooter
          status={
            status && alternativeButton ? (
              <div className="confirm-footer-both">
                <span>{status}</span>
                {alternativeButton}
              </div>
            ) : (
              (alternativeButton ?? status)
            )
          }
        >
          <Button variant="default" onClick={onClose}>
            {cancelLabel ?? <Trans>Cancel</Trans>}
          </Button>
          <Button color={tone === 'danger' ? 'var(--danger-fill)' : undefined} loading={loading} disabled={confirmDisabled || alternative?.loading} onClick={onConfirm}>
            {confirmLabel}
          </Button>
        </ModalFooter>
      </Stack>
    </Modal>
  )
}
