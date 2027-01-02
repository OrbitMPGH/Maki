import type { ReactNode } from 'react'
import { Button, Group, Stack, Text, Title } from '@mantine/core'
import { IconArchive, IconCloudOff, IconPlus, IconQuestionMark, type Icon } from '../../lib/icons'
import { Link } from 'react-router-dom'
import { IconBrandMark } from '../IconBrandMark'

type Art = 'shelf' | 'missing' | 'offline' | 'archive'
type Mood = 'asleep' | 'asking' | 'pleased'

/**
 * What a section says when it has nothing to show: a plain statement, one line on what would fill
 * it, and at most one thing to do about it. Left-aligned with the content it stands in for.
 * `compact` is for a section of an operational page, where an empty queue is the normal state and
 * should not take the screen.
 *
 * `art` is for when the whole page is empty rather than one section of it (an empty library, a
 * series or route that doesn't exist, no connection): centred in the page, over a row of empty cover
 * slots (`shelf`, or `offline` and `archive` with their own sign in the middle one) or a lone blank
 * cover (`missing`, or the series' own when `cover` is known), with room for a second action. `hint`
 * is one line showing where to find what fills the page.
 *
 * `mood` puts the mascot beside the text of the inline form (asleep for an empty queue or list,
 * pleased when there is nothing left to deal with, asking when it needs something from you).
 *
 * `framed` is for a section whose content is a table or list: the inline form sits in a dashed
 * outline of the space the rows would fill, so the state holds the table's place on the page
 * instead of floating above blank space. Inside a card that stays, leave it off: the card is the frame.
 */
export function EmptyState({
  title,
  description,
  actionLabel,
  actionTo,
  onAction,
  actionLoading,
  compact,
  framed,
  art,
  mood,
  code,
  cover,
  hint,
  quietAction,
  headingOrder = 2,
  actionIcon,
  secondaryActionLabel,
  secondaryActionTo,
  secondaryActionIcon,
}: {
  title: string
  description?: ReactNode
  actionLabel?: string
  actionTo?: string
  onAction?: () => void
  /** Spins the `onAction` button while what it started is still running, and blocks a second click. */
  actionLoading?: boolean
  compact?: boolean
  framed?: boolean
  art?: Art
  mood?: Mood
  /** Printed on the `missing` cover: the id or path that led nowhere. */
  code?: string
  /** The cover of the series something is missing from, drawn instead of the blank `missing` one. */
  cover?: string | null
  /** Page art only. */
  hint?: ReactNode
  /** Page art only: the action leads away instead of filling the page, so it is not the filled button. */
  quietAction?: boolean
  /** 1 when the page has no header of its own above the state. */
  headingOrder?: 1 | 2
  actionIcon?: ReactNode
  secondaryActionLabel?: string
  secondaryActionTo?: string
  secondaryActionIcon?: ReactNode
}) {
  if (art) {
    return (
      <div className="empty-state empty-state--page">
        {art === 'missing' ? (
          cover ? (
            <img className="empty-state-cover" src={cover} alt="" />
          ) : (
            <MissingArt code={code} />
          )
        ) : art === 'offline' ? (
          <ShelfArt icon={IconCloudOff} />
        ) : art === 'archive' ? (
          <ShelfArt icon={IconArchive} />
        ) : (
          <ShelfArt addTo={actionTo} icon={IconPlus} />
        )}
        <Title order={headingOrder} className="empty-state-title">
          {title}
        </Title>
        {description && <Text className="empty-state-description">{description}</Text>}
        {hint && <div className="empty-state-hint">{hint}</div>}
        {(actionLabel || secondaryActionLabel) && (
          <div className="empty-state-actions">
            {actionLabel &&
              (actionTo ? (
                <Button
                  component={Link}
                  to={actionTo}
                  size="md"
                  variant={quietAction ? 'default' : undefined}
                  leftSection={actionIcon}
                >
                  {actionLabel}
                </Button>
              ) : (
                <Button onClick={onAction} loading={actionLoading} size="md" leftSection={actionIcon}>
                  {actionLabel}
                </Button>
              ))}
            {secondaryActionLabel && secondaryActionTo && (
              <Button
                component={Link}
                to={secondaryActionTo}
                size="md"
                variant="default"
                leftSection={secondaryActionIcon}
              >
                {secondaryActionLabel}
              </Button>
            )}
          </div>
        )}
      </div>
    )
  }

  const lines = (
    <>
      <Text className="empty-state-title">{title}</Text>
      {description && (
        <Text c="var(--ink-3)" size="sm" maw={520}>
          {description}
        </Text>
      )}
      {actionLabel &&
        (actionTo ? (
          <Button component={Link} to={actionTo} mt="sm" variant="default" size="sm">
            {actionLabel}
          </Button>
        ) : (
          <Button onClick={onAction} loading={actionLoading} mt="sm" variant="default" size="sm">
            {actionLabel}
          </Button>
        ))}
    </>
  )
  const py = framed ? 'lg' : compact ? 'sm' : 'xl'
  const px = framed ? 'lg' : undefined

  if (mood) {
    return (
      <Group
        className="empty-state"
        data-compact={compact || undefined}
        data-framed={framed || undefined}
        gap={16}
        wrap="nowrap"
        align={description || actionLabel ? 'flex-start' : 'center'}
        py={py}
        px={px}
      >
        <span className="brand-mark empty-state-mark">
          <IconBrandMark mood={mood} size={40} />
        </span>
        <Stack align="flex-start" gap={4}>
          {lines}
        </Stack>
      </Group>
    )
  }

  return (
    <Stack
      className="empty-state"
      data-compact={compact || undefined}
      data-framed={framed || undefined}
      align="flex-start"
      gap={4}
      py={py}
      px={px}
    >
      {lines}
    </Stack>
  )
}

/**
 * Five cover slots fading out from a highlighted middle one. The middle slot also links to the
 * primary action for pointer users; it stays out of the tab order and the accessibility tree
 * because the button below is the same action.
 */
function ShelfArt({ addTo, icon: MiddleIcon }: { addTo?: string; icon: Icon }) {
  const lines = (
    <>
      <span className="empty-shelf-line" />
      <span className="empty-shelf-line" />
    </>
  )
  const middle = (
    <>
      <span className="empty-shelf-cover">
        <span className="empty-shelf-plus">
          <MiddleIcon size={24} />
        </span>
      </span>
      {lines}
    </>
  )
  return (
    <div className="empty-shelf" aria-hidden>
      {[2, 1, 0, 1, 2].map((depth, i) =>
        depth === 0 && addTo ? (
          <Link key={i} to={addTo} tabIndex={-1} className="empty-shelf-slot" data-depth={depth}>
            {middle}
          </Link>
        ) : (
          <div key={i} className="empty-shelf-slot" data-depth={depth}>
            {depth === 0 ? middle : <><span className="empty-shelf-cover" />{lines}</>}
          </div>
        ),
      )}
    </div>
  )
}

function MissingArt({ code }: { code?: string }) {
  return (
    <div className="empty-missing" aria-hidden>
      <span className="empty-missing-cover" data-back />
      <span className="empty-missing-cover">
        <span className="empty-missing-mark">
          <IconQuestionMark size={26} />
        </span>
        {code && <span className="empty-missing-code">{code}</span>}
      </span>
    </div>
  )
}
