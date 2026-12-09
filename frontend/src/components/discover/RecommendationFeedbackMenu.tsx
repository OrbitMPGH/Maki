import { useEffect, useRef, useState } from 'react'
import { errorText } from '../../api/errorText'
import { ActionIcon, Button, Group, Menu, Text, Tooltip } from '@mantine/core'
import { useQueryClient } from '@tanstack/react-query'
import { randomUUID } from '../../lib/uuid'
import { ApiError } from '../../api/client'
import { notifications } from '../../lib/toast'
import {
  IconDots,
  IconEye,
  IconEyeOff,
  IconClock,
  IconThumbUp,
  IconThumbDown,
} from '../../lib/icons'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import {
  useFeedbackState, useMutateFeedback, useMutateFranchiseFeedback, useUndoFeedback,
  type FeedbackState,
} from '../../api/recommendationFeedback'

type Command = {
  id: number
  action: string
  medium?: string
  expectedRevision: number
  clientMutationId: string
}

/**
 * Feedback actions for one catalogue title.
 *
 * Renders nothing for an item with no usable catalogue id, which is the only case where feedback is
 * meaningless: a synthetic activity row has nothing to record feedback against. Every other card is
 * fair game, including the browse rails: hiding a title there is the same fact about the same work.
 */
export function RecommendationFeedbackMenu({
  providerId,
  compact = false,
}: {
  providerId: string
  /** Borderless icons for a card footer; a pressed thumb still fills. */
  compact?: boolean
}) {
  const id = Number(providerId)
  const { t } = useLingui()
  const describe = useDescribe()
  const { data: state, isLoading } = useFeedbackState(id)
  const mutation = useMutateFeedback()
  const franchise = useMutateFranchiseFeedback()
  const undo = useUndoFeedback()
  const queryClient = useQueryClient()
  const [queuedSentiment, setQueuedSentiment] = useState<'none' | 'liked' | 'disliked' | null>(null)
  const queuedActionRef = useRef<'like' | 'dislike' | 'clear-sentiment' | null>(null)
  const inFlightRef = useRef(false)
  const mountedRef = useRef(true)

  useEffect(() => {
    mountedRef.current = true
    return () => {
      mountedRef.current = false
      queuedActionRef.current = null
    }
  }, [])
  useEffect(() => {
    queuedActionRef.current = null
    setQueuedSentiment(null)
  }, [id])

  if (!Number.isSafeInteger(id) || id <= 0) return null

  const sentiment = queuedSentiment ?? state?.sentiment ?? 'none'
  const suppression = state?.suppression ?? 'none'
  const suppressed = suppression === 'hidden' || suppression === 'dismissed'
  const exposed = (state?.exposure.length ?? 0) > 0

  function queueOrSubmitThumb(target: 'like' | 'dislike') {
    const nextAction =
      (target === 'like' && sentiment === 'liked') || (target === 'dislike' && sentiment === 'disliked')
        ? 'clear-sentiment'
        : target
    if (inFlightRef.current) {
      queuedActionRef.current = nextAction
      setQueuedSentiment(nextAction === 'like' ? 'liked' : nextAction === 'dislike' ? 'disliked' : 'none')
      return
    }
    void submit(nextAction)
  }

  async function submit(action: string, medium?: string, retry?: Command) {
    if (!retry && (inFlightRef.current || franchise.isPending || undo.isPending)) return
    inFlightRef.current = true
    // Falling back to 0 is what a title with no feedback yet needs. If the state query failed rather
    // than 404'd, a wrong guess here comes back as a 409 carrying the real state, which is a better
    // outcome than the disabled button this used to render.
    const latest = queryClient.getQueryData<FeedbackState | null>(['feedback-state', id]) ?? state
    const command: Command = retry ?? {
      id, action, medium, expectedRevision: latest?.revision ?? 0,
      clientMutationId: randomUUID(),
    }
    let nextRevision: number | null = null
    try {
      const result = await mutation.mutateAsync(command)
      nextRevision = result.state.revision
      // If the reader already queued a follow-up thumb click while this request was in flight,
      // skip the intermediate toast and send the latest intent against the fresh revision.
      if (mountedRef.current && queuedActionRef.current) {
        return
      }
      // Previously a no-op returned silently, so pressing Hide on an already-hidden title looked
      // like a dead button. Say that nothing changed instead.
      if (!result.changed) {
        notifications.show({
          message: result.shortlistRemoved
            ? t`No change: this title was already in that state. It also left your shortlist.`
            : t`No change: this title was already in that state.`,
        })
        return
      }
      const eventId = result.eventId
      const revision = result.state.revision
      // Seen is neutral on purpose, so the opinion is offered here as a follow-up.
      const offerOpinion = command.action === 'mark-exposed' && result.state.sentiment === 'none'
      const opinion = (action: 'like' | 'dislike') => {
        notifications.hide(toast)
        void submit(action, undefined, {
          id, action, expectedRevision: revision, clientMutationId: randomUUID(),
        })
      }
      const toast = notifications.show({
        message: <Group gap="xs" wrap="wrap">
          <Text size="sm">{describe(result.feedbackEffect, result.queueEffect, result.shortlistRemoved)}</Text>
          {offerOpinion && <>
            <Button size="xs" variant="subtle" leftSection={<IconThumbUp size={16} />} onClick={() => opinion('like')}>
              <Trans>Liked it</Trans>
            </Button>
            <Button size="xs" variant="subtle" leftSection={<IconThumbDown size={16} />} onClick={() => opinion('dislike')}>
              <Trans>Disliked it</Trans>
            </Button>
          </>}
          {eventId && <Button size="xs" variant="subtle" onClick={() => {
            undo.mutateAsync({
              eventId, expectedRevision: revision,
              clientMutationId: randomUUID(),
            }).catch((error: unknown) => {
              const reason = errorText(error)
              notifications.show({ color: 'var(--danger)', message: t`Could not undo: ${reason}` })
            })
          }}><Trans>Undo</Trans></Button>}
        </Group>,
        autoClose: 8000,
        withAction: true,
      })
    } catch (error) {
      queuedActionRef.current = null
      if (mountedRef.current) setQueuedSentiment(null)
      const reason = errorText(error)
      // A conflict means the revision was stale, so a retry has to start again from the current one.
      const stale = error instanceof ApiError && error.status === 409
      notifications.show({
        color: 'var(--danger)', autoClose: false, message: <Group gap="xs" wrap="wrap">
          <Text size="sm"><Trans>Could not update feedback: {reason}</Trans></Text>
          <Button size="xs" variant="subtle" onClick={() => void submit(action, medium, stale ? undefined : command)}>
            <Trans>Retry</Trans>
          </Button>
        </Group>,
      })
    } finally {
      inFlightRef.current = false
      const pending = queuedActionRef.current
      if (pending && nextRevision !== null && mountedRef.current) {
        queuedActionRef.current = null
        setQueuedSentiment(null)
        const currentSentiment =
          queryClient.getQueryData<FeedbackState | null>(['feedback-state', id])?.sentiment ?? 'none'
        const desiredSentiment = pending === 'like' ? 'liked' : pending === 'dislike' ? 'disliked' : 'none'
        if (currentSentiment !== desiredSentiment) {
          void submit(pending, undefined, {
            id,
            action: pending,
            expectedRevision: nextRevision,
            clientMutationId: randomUUID(),
          })
        }
      } else if (mountedRef.current) {
        queuedActionRef.current = null
        setQueuedSentiment(null)
      }
    }
  }

  async function submitFranchise() {
    try {
      const result = await franchise.mutateAsync({
        id, action: 'hide', clientMutationId: randomUUID(),
      })
      const count = result.changed
      notifications.show({
        message: count === 0
          ? t`No change: the whole franchise was already hidden.`
          : <Text size="sm">
            <Plural value={count} one="Hidden # title" other="Hidden # titles" />
            {' '}
            <Trans>Restore any of them from Manage signals.</Trans>
            {result.shortlistRemoved && <> <Trans>The ones on your shortlist left it.</Trans></>}
          </Text>,
        autoClose: 8000,
      })
    } catch (error) {
      const reason = errorText(error)
      notifications.show({
        color: 'var(--danger)', autoClose: false, message: <Group gap="xs" wrap="wrap">
          <Text size="sm"><Trans>Could not update feedback: {reason}</Trans></Text>
          <Button size="xs" variant="subtle" onClick={() => void submitFranchise()}>
            <Trans>Retry</Trans>
          </Button>
        </Group>,
      })
    }
  }

  const nonThumbBusy = franchise.isPending || undo.isPending
  const idle = compact ? 'subtle' : 'default'
  const iconSize = compact ? 'md' : 'lg'

  return (
    <Group gap={compact ? 2 : 'xs'} wrap="nowrap" justify="center" className={compact ? 'feedback-actions' : undefined}>
      <Tooltip label={sentiment === 'liked' ? t`Remove your thumbs up` : t`More like this`} withArrow zIndex={2001}>
        <ActionIcon
          size={iconSize} variant={sentiment === 'liked' ? 'filled' : idle} color="var(--ok)"
          c={sentiment === 'liked' ? 'var(--ok-on)' : undefined}
          disabled={isLoading || nonThumbBusy} aria-pressed={sentiment === 'liked'} aria-label={t`Thumbs up`}
          onClick={() => queueOrSubmitThumb('like')}
        >
          <IconThumbUp size={18} />
        </ActionIcon>
      </Tooltip>
      <Tooltip label={sentiment === 'disliked' ? t`Remove your thumbs down` : t`Not for me`} withArrow zIndex={2001}>
        <ActionIcon
          size={iconSize} variant={sentiment === 'disliked' ? 'filled' : idle} color="var(--danger)"
          c={sentiment === 'disliked' ? 'var(--danger-on)' : undefined}
          disabled={isLoading || nonThumbBusy} aria-pressed={sentiment === 'disliked'} aria-label={t`Thumbs down`}
          onClick={() => queueOrSubmitThumb('dislike')}
        >
          <IconThumbDown size={18} />
        </ActionIcon>
      </Tooltip>

      <Menu withinPortal position="bottom-end" width={260} zIndex={2000} shadow="md">
        <Menu.Target>
          <Tooltip label={t`More feedback options`} withArrow zIndex={2001}>
            <ActionIcon size={iconSize} variant={idle} aria-label={t`More recommendation feedback actions`}>
              <IconDots size={18} />
            </ActionIcon>
          </Tooltip>
        </Menu.Target>
        <Menu.Dropdown>
          <Menu.Label>{t`Change this title only`}</Menu.Label>
          <Menu.Item leftSection={<IconEyeOff size={16} />} disabled={suppression === 'hidden'} onClick={() => void submit('hide')}>
            {t`Hide this title`}
          </Menu.Item>
          <Menu.Item leftSection={<IconClock size={16} />} disabled={suppression === 'dismissed'} onClick={() => void submit('dismiss')}>
            {t`Dismiss for 30 days`}
          </Menu.Item>
          <Menu.Divider />
          <Menu.Label>{t`Whole franchise`}</Menu.Label>
          <Menu.Item leftSection={<IconEyeOff size={16} />} onClick={() => void submitFranchise()}>
            {t`Hide this and its franchise`}
          </Menu.Item>
          <Menu.Divider />
          <Menu.Label>{t`Already read or seen`}</Menu.Label>
          <Menu.Item leftSection={<IconEye size={16} />} onClick={() => void submit('mark-exposed', 'manga')}>
            {t`Read manga elsewhere`}
          </Menu.Item>
          <Menu.Item leftSection={<IconEye size={16} />} onClick={() => void submit('mark-exposed', 'anime')}>
            {t`Seen anime`}
          </Menu.Item>
          <Menu.Item leftSection={<IconEye size={16} />} onClick={() => void submit('mark-exposed', 'both')}>
            {t`Both`}
          </Menu.Item>
          <Menu.Divider />
          <Menu.Item disabled={!suppressed} onClick={() => void submit('clear-suppression')}>
            {t`Restore hidden or dismissed title`}
          </Menu.Item>
          <Menu.Item disabled={!exposed} onClick={() => void submit('clear-exposure')}>{t`Clear read or seen`}</Menu.Item>
          <Text size="xs" c="var(--ink-3)" px="sm" py="xs">
            {t`A thumbs down hides this title and pushes down titles closer to it than to what you kept. Hide only removes it.`}
          </Text>
        </Menu.Dropdown>
      </Menu>
    </Group>
  )
}

function useDescribe() {
  const { t } = useLingui()
  return (feedbackEffect: string, queueEffect: string, shortlistRemoved: boolean): string => {
    switch (feedbackEffect) {
      case 'positive-title':
        return shortlistRemoved
          ? t`Thumbs up. This title now steers your recommendations, and it will not be recommended back to you. It also left your shortlist.`
          : t`Thumbs up. This title now steers your recommendations, and it will not be recommended back to you.`
      case 'negative-taste':
        return shortlistRemoved
          ? t`Thumbs down. This title is out, and titles closer to it than to what you kept rank lower. It also left your shortlist.`
          : t`Thumbs down. This title is out, and titles closer to it than to what you kept rank lower.`
      case 'negative-title':
        return shortlistRemoved
          ? t`Removed from recommendations. Only this title: its genres and author are unaffected. It also left your shortlist.`
          : t`Removed from recommendations. Only this title: its genres and author are unaffected.`
      case 'temporary':
        return shortlistRemoved
          ? t`Dismissed for 30 days. It comes back on its own. It also left your shortlist.`
          : t`Dismissed for 30 days. It comes back on its own.`
      case 'neutral-exposure':
        return shortlistRemoved
          ? t`Marked as already read or seen. Your taste profile was not changed. It also left your shortlist.`
          : t`Marked as already read or seen. Your taste profile was not changed.`
      default:
        if (queueEffect === 'suppressed') {
          return shortlistRemoved
            ? t`Updated. This title stays out of recommendations. It also left your shortlist.`
            : t`Updated. This title stays out of recommendations.`
        }
        return shortlistRemoved
          ? t`Updated. This title can appear in recommendations again. It also left your shortlist.`
          : t`Updated. This title can appear in recommendations again.`
    }
  }
}
