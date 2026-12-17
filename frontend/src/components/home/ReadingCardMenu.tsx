import { useLayoutEffect, useRef, useState, type RefObject } from 'react'
import { LazyOverlay } from '../LazyOverlay'
import { useQueryClient } from '@tanstack/react-query'
import { errorText } from '../../api/errorText'
import { useNavigate } from 'react-router-dom'
import { ActionIcon, Button, Group, Menu, Text } from '@mantine/core'
import { notifications } from '../../lib/toast'
import { IconArrowRight, IconBan, IconDots, IconEyeOff, IconPlayerPause } from '../../lib/icons'
import { Trans, useLingui } from '@lingui/react/macro'
import { readingStatusVersion, useHideHomeReading, useSetReadingStatus, type HomeReadingItem } from '../../api/hooks'
import type { SeriesDto } from '../../api/types'
import type { ReadingStatus } from '../ui/status'
import { rememberCoverNear } from '../../lib/pageTransition'

/**
 * The small menu on a reading-rail card or tile. A sibling of the card's link, never inside it:
 * React bubbles clicks out of the portalled dropdown along the component tree, so a menu inside
 * the link would open the reader on every item click. Defers Mantine's `<Menu>` mount until
 * clicked (matching `CoverCardMenu`) so idle cards carry no floating-ui instances.
 */
export function ReadingCardMenu({
  item,
  className,
  variant = 'filled',
  size = 28,
}: {
  item: HomeReadingItem
  className: string
  /** `default` sits it in a row of buttons; the filled round default floats over a cover. */
  variant?: 'filled' | 'default'
  size?: number
}) {
  const { t } = useLingui()
  const [open, setOpen] = useState(false)
  const [menuMounted, setMenuMounted] = useState(false)
  const buttonRef = useRef<HTMLButtonElement>(null)
  const closedByPress = useRef(false)
  const { seriesTitle } = item

  const close = () => {
    setOpen(false)
    setTimeout(() => {
      const active = document.activeElement
      if (!active || active === document.body) buttonRef.current?.focus()
    })
  }

  const trigger = (
    <ActionIcon
      ref={buttonRef}
      className={className}
      variant={variant}
      radius={variant === 'filled' ? 'xl' : 'md'}
      size={size}
      aria-label={t`More options for ${seriesTitle}`}
      aria-haspopup="menu"
      aria-expanded={open}
      data-expanded={open || undefined}
      onPointerDown={() => {
        closedByPress.current = open
      }}
      onClick={() => {
        if (closedByPress.current) {
          closedByPress.current = false
          return
        }
        setOpen(true)
      }}
    >
      <IconDots size={16} />
    </ActionIcon>
  )

  useLayoutEffect(() => {
    if (!open) return
    const active = document.activeElement
    if (!active || active === document.body) buttonRef.current?.focus()
  }, [open])

  // The menu wraps the trigger, so mounting it remounts the button: it mounts on the first open and
  // then stays, which keeps focus on the button after a close and lets the close transition run.
  if (open && !menuMounted) setMenuMounted(true)
  if (!menuMounted) return trigger

  return (
    <LazyOverlay open={open}>
      {(committed) => (
        <ReadingCardMenuDropdown
          item={item}
          trigger={trigger}
          anchorRef={buttonRef}
          opened={committed && open}
          onClose={close}
        />
      )}
    </LazyOverlay>
  )
}

function ReadingCardMenuDropdown({
  item,
  trigger,
  anchorRef,
  opened,
  onClose,
}: {
  item: HomeReadingItem
  trigger: React.ReactNode
  anchorRef: RefObject<HTMLButtonElement | null>
  opened: boolean
  onClose: () => void
}) {
  const { t } = useLingui()
  const navigate = useNavigate()
  const queryClient = useQueryClient()
  const hide = useHideHomeReading()
  const setReadingStatus = useSetReadingStatus()
  const pendingRef = useRef(false)
  const { seriesId, seriesTitle } = item

  // mutateAsync, not mutate with callbacks: the optimistic update unmounts this card at once, and
  // per-call callbacks never fire for a component that is gone.
  const updateStatus = async (status: Extract<ReadingStatus, 'OnHold' | 'Dropped'>) => {
    if (pendingRef.current) return
    pendingRef.current = true
    onClose()
    const cached =
      queryClient.getQueryData<SeriesDto>(['series', seriesId])?.readingStatus ??
      queryClient.getQueryData<SeriesDto[]>(['series'])?.find((s) => s.id === seriesId)?.readingStatus
    const previousStatus: ReadingStatus =
      cached && cached !== 'OnHold' && cached !== 'Dropped' ? (cached as ReadingStatus) : 'Reading'
    try {
      await setReadingStatus.mutateAsync({ seriesId, status })
    } catch (error) {
      pendingRef.current = false
      const reason = errorText(error)
      notifications.show({ color: 'var(--danger)', message: t`Could not update ${seriesTitle}: ${reason}` })
      return
    }
    const appliedVersion = readingStatusVersion(seriesId)
    let undone = false
    const id = notifications.show({
      id: `reading-status-${seriesId}`,
      autoClose: 8000,
      withAction: true,
      message: (
        <Group gap="xs" wrap="nowrap" justify="space-between">
          <Text size="sm">
            {status === 'OnHold' ? (
              <Trans>Put {seriesTitle} on hold.</Trans>
            ) : (
              <Trans>Dropped {seriesTitle}.</Trans>
            )}
          </Text>
          <Button
            size="xs"
            variant="subtle"
            style={{ flexShrink: 0 }}
            onClick={() => {
              if (undone) return
              undone = true
              notifications.hide(id)
              // Skip if another status change ran for this series since this toast appeared.
              if (readingStatusVersion(seriesId) !== appliedVersion) return
              const currentStatus =
                queryClient.getQueryData<SeriesDto>(['series', seriesId])?.readingStatus ??
                queryClient.getQueryData<SeriesDto[]>(['series'])?.find((s) => s.id === seriesId)?.readingStatus
              if (currentStatus != null && currentStatus !== status) return
              setReadingStatus.mutateAsync({ seriesId, status: previousStatus }).catch((error: unknown) => {
                const reason = errorText(error)
                notifications.show({ color: 'var(--danger)', message: t`Could not restore ${seriesTitle}: ${reason}` })
              })
            }}
          >
            <Trans>Undo</Trans>
          </Button>
        </Group>
      ),
    })
  }

  const remove = async () => {
    if (pendingRef.current) return
    pendingRef.current = true
    onClose()
    try {
      await hide.mutateAsync({ seriesId, hidden: true })
    } catch (error) {
      pendingRef.current = false
      const reason = errorText(error)
      notifications.show({ color: 'var(--danger)', message: t`Could not remove ${seriesTitle}: ${reason}` })
      return
    }
    let undone = false
    const id = notifications.show({
      id: `home-hide-${seriesId}`,
      autoClose: 8000,
      withAction: true,
      message: (
        <Group gap="xs" wrap="nowrap" justify="space-between">
          <Text size="sm">
            <Trans>Removed {seriesTitle}. It comes back when you read it again.</Trans>
          </Text>
          <Button
            size="xs"
            variant="subtle"
            style={{ flexShrink: 0 }}
            onClick={() => {
              if (undone) return
              undone = true
              notifications.hide(id)
              hide.mutateAsync({ seriesId, hidden: false }).catch((error: unknown) => {
                const reason = errorText(error)
                notifications.show({ color: 'var(--danger)', message: t`Could not restore ${seriesTitle}: ${reason}` })
              })
            }}
          >
            <Trans>Undo</Trans>
          </Button>
        </Group>
      ),
    })
  }

  return (
    <Menu opened={opened} onChange={(next) => !next && onClose()} withinPortal position="bottom-end" shadow="md">
      <Menu.Target>{trigger}</Menu.Target>
      <Menu.Dropdown>
        <Menu.Item
          leftSection={<IconArrowRight size={16} />}
          onClick={() => {
            rememberCoverNear(seriesId, anchorRef.current)
            navigate(`/series/${seriesId}`)
          }}
        >
          <Trans>Open series</Trans>
        </Menu.Item>
        <Menu.Divider />
        <Menu.Item leftSection={<IconPlayerPause size={16} />} onClick={() => void updateStatus('OnHold')}>
          <Trans>Put on hold</Trans>
        </Menu.Item>
        <Menu.Item leftSection={<IconBan size={16} />} onClick={() => void updateStatus('Dropped')}>
          <Trans>Drop</Trans>
        </Menu.Item>
        <Menu.Divider />
        <Menu.Item leftSection={<IconEyeOff size={16} />} onClick={() => void remove()}>
          <Trans>Remove from Continue reading</Trans>
        </Menu.Item>
      </Menu.Dropdown>
    </Menu>
  )
}
