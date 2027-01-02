import { useCallback } from 'react'
import { Button, Group, Text } from '@mantine/core'
import { plural, t } from '@lingui/core/macro'
import { Trans } from '@lingui/react/macro'
import { useQueryClient, type QueryClient } from '@tanstack/react-query'
import { ApiError } from '../../api/client'
import { errorText } from '../../api/errorText'
import {
  executeFeedback,
  executeUndoFeedback,
  type FeedbackCommand,
  type FeedbackMutation,
  type FeedbackState,
  type UndoFeedbackCommand,
} from '../../api/recommendationFeedback'
import { executeRestoreShortlistEntry } from '../../api/shortlist'
import { IconThumbDown, IconThumbUp } from '../../lib/icons'
import { forget, willLeave, willReturn } from '../../lib/reflow'
import { notifications } from '../../lib/toast'
import { randomUUID } from '../../lib/uuid'

export interface FeedbackTitle {
  id: number
  /** For the Undo toast; the server's answer names the title without them. */
  title?: string
  cover?: string | null
}

interface FeedbackCaller {
  client: QueryClient
  /** What it throws ends in a toast with Retry. */
  send: (command: FeedbackCommand) => Promise<FeedbackMutation>
  undo: (command: UndoFeedbackCommand) => Promise<unknown>
  /** What the toast's buttons ask for: the same command again, or a new one without `command`. */
  again: (action: string, medium?: string, command?: FeedbackCommand) => void
  /** A later press already waits for this one, so its toast is left out. */
  superseded?: () => boolean
}

/** The revision this browser last saw for a title. 0 is what a title without feedback has. */
export const knownRevision = (client: QueryClient, id: number, fallback?: FeedbackState | null) =>
  (client.getQueryData<FeedbackState | null>(['feedback-state', id]) ?? fallback)?.revision ?? 0

/**
 * Sends one feedback command and says what came of it: the lists let the title go or take it back,
 * the toast offers Undo, a refusal offers Retry. Resolves to the new revision, or null when refused.
 */
export async function sendFeedback(
  { id, title, cover }: FeedbackTitle,
  command: FeedbackCommand,
  { client, send, undo, again, superseded }: FeedbackCaller,
): Promise<number | null> {
  // Where the title may be on screen: the rails, and the reader's shortlist.
  const listed = [`title:${id}`, `shortlist:${id}`]
  const removes = !command.action.startsWith('clear-')
  if (removes) willLeave(...listed)
  else willReturn(...listed)
  try {
    const result = await send(command)
    const revision = result.state.revision
    if (superseded?.()) return revision
    const restoreEntries = async () => {
      for (const entry of result.shortlistEntries ?? []) await executeRestoreShortlistEntry(client, entry)
    }
    // A press that changes nothing still answers, or it looks like a dead button.
    if (!result.changed) {
      if (!result.shortlistRemoved) {
        notifications.show({ message: t`No change: this title was already in that state.` })
        return revision
      }
      // Hidden before and saved again since: what it did is take the title off the shortlist.
      notifications.undo({
        autoClose: 8000,
        name: title ?? result.state.title ?? t`This title`,
        cover: cover ?? result.state.coverUrl,
        did: t`Left your shortlist`,
        onUndo: () => {
          willReturn(`shortlist:${id}`)
          return restoreEntries()
        },
      })
      return revision
    }
    const eventId = result.eventId
    // Seen is neutral on purpose, so the opinion is offered here as a follow-up.
    const offerOpinion = command.action === 'mark-exposed' && result.state.sentiment === 'none'
    const opinion = (action: 'like' | 'dislike') =>
      again(action, undefined, { id, action, expectedRevision: revision, clientMutationId: randomUUID() })
    const did = result.shortlistRemoved
      ? `${describe(result.feedbackEffect, result.queueEffect)} · ${t`Left your shortlist`}`
      : describe(result.feedbackEffect, result.queueEffect)
    if (!eventId) {
      notifications.show({ message: did, autoClose: 8000 })
      return revision
    }
    // One id for every try: an Undo pressed again, after a shortlist entry failed to come back, is answered again.
    const undoing = { eventId, expectedRevision: revision, clientMutationId: randomUUID() }
    notifications.undo({
      autoClose: 8000,
      name: title ?? result.state.title ?? t`This title`,
      cover: cover ?? result.state.coverUrl,
      did,
      join: command.action === 'dismiss'
        ? {
            action: 'feedback-dismiss',
            did: (count) => plural(count, { one: '# dismissed for 30 days', other: '# dismissed for 30 days' }),
          }
        : command.action === 'hide'
          ? {
              action: 'feedback-hide',
              did: (count) =>
                plural(count, { one: '# hidden from recommendations', other: '# hidden from recommendations' }),
            }
          : command.action === 'dislike'
            ? {
                action: 'feedback-dislike',
                did: (count) => plural(count, { one: '# hidden. Fewer like this', other: '# hidden. Fewer like these' }),
              }
            : undefined,
      also: offerOpinion
        ? [
            { label: t`Liked it`, icon: IconThumbUp, onClick: () => opinion('like') },
            { label: t`Disliked it`, icon: IconThumbDown, onClick: () => opinion('dislike') },
          ]
        : undefined,
      onUndo: async () => {
        if (removes) willReturn(...listed)
        await undo(undoing)
        await restoreEntries()
      },
    })
    return revision
  } catch (error) {
    forget(...listed)
    const reason = errorText(error)
    // A conflict means the revision was stale, so a retry has to start again from the current one.
    const stale = error instanceof ApiError && error.status === 409
    notifications.show({
      color: 'var(--danger)', autoClose: false, message: <Group gap="xs" wrap="wrap">
        <Text size="sm"><Trans>Could not update feedback: {reason}</Trans></Text>
        <Button
          size="xs"
          variant="subtle"
          onClick={() => again(command.action, command.medium, stale ? undefined : command)}
        >
          <Trans>Retry</Trans>
        </Button>
      </Group>,
    })
    return null
  }
}

/** Titles with a press on its way, so a second one before the card goes sends nothing. */
const sending = new Set<number>()

function takeOut(client: QueryClient, entry: FeedbackTitle, action: 'dislike' | 'hide', retry?: FeedbackCommand) {
  const { id } = entry
  if (sending.has(id) || !Number.isSafeInteger(id) || id <= 0) return
  sending.add(id)
  const command = retry ?? { id, action, expectedRevision: knownRevision(client, id), clientMutationId: randomUUID() }
  void sendFeedback(entry, command, {
    client,
    // A card has no feedback state to read a revision from, so a conflict is settled on the way.
    send: (sent) => executeFeedback(client, sent, true),
    undo: (sent) => executeUndoFeedback(client, sent),
    again: (_action, _medium, sent) => takeOut(client, entry, action, sent),
  }).finally(() => sending.delete(id))
}

/** Hides a title and pushes titles like it down, with Undo. */
export const notForMe = (client: QueryClient, entry: FeedbackTitle) => takeOut(client, entry, 'dislike')

/** Hides a title and nothing else, with Undo. */
export const hideTitle = (client: QueryClient, entry: FeedbackTitle) => takeOut(client, entry, 'hide')

/**
 * "Not for me" for a title wherever it is shown: the thumbs down that hides it and pushes titles like
 * it down, with Undo. One function per page that keeps its identity, so cards can share it, and
 * everything it starts finishes after the card has gone. Does nothing for an id that is no
 * catalogue id.
 */
export function useNotForMe(): (entry: FeedbackTitle) => void {
  const client = useQueryClient()
  return useCallback((entry) => notForMe(client, entry), [client])
}

function describe(feedbackEffect: string, queueEffect: string): string {
  switch (feedbackEffect) {
    case 'positive-title':
      return t`Thumbs up, so it steers your recommendations`
    case 'negative-taste':
      return t`Hidden. Fewer like this`
    case 'negative-title':
      return t`Hidden from recommendations`
    case 'temporary':
      return t`Dismissed for 30 days`
    case 'neutral-exposure':
      return t`Marked as read or seen`
    default:
      return queueEffect === 'suppressed' ? t`Stays out of recommendations` : t`Can be recommended again`
  }
}
