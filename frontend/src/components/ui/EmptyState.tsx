import { Muted, DefBtn } from '@/components/ui/Text'
import type { ReactNode } from 'react'
import { Button, Group, Stack, Text, Title } from '@mantine/core'
import { IconCloudOff, IconPlus, IconQuestionMark, type Icon } from '@/lib/icons'
import { Link } from 'react-router-dom'
import { IconBrandMark } from '../IconBrandMark'

type Art = 'shelf' | 'missing' | 'offline'
export type EmptyMood = 'asleep' | 'asking' | 'pleased'
type Mood = EmptyMood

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
  headingOrder = 2,
  actionIcon,
  secondaryActionLabel,
  secondaryActionTo,
  secondaryActionIcon,
}:  {
  title: string; description?: ReactNode; actionLabel?: string; actionTo?: string; onAction?: () => void; actionLoading?: boolean;
  compact?: boolean; framed?: boolean; art?: Art; mood?: Mood; code?: string; headingOrder?: 1 | 2; actionIcon?: ReactNode;
  secondaryActionLabel?: string; secondaryActionTo?: string; secondaryActionIcon?: ReactNode;
}) {
  if (art) {
    return (
      <div className="empty-state empty-state--page">
        {art === 'missing' ? (<MissingArt code={code} />) : art === 'offline' ? (<ShelfArt icon={IconCloudOff} />) : (<ShelfArt addTo={actionTo} icon={IconPlus} />)}
        <Title order={headingOrder} className="empty-state-title"> {title} </Title>
        {description && <Text className="empty-state-description">{description}</Text>}
        {(actionLabel || secondaryActionLabel) && (
          <div className="empty-state-actions">
            {actionLabel &&
              (actionTo ? (<Button component={Link} to={actionTo} size="md" leftSection={actionIcon}> {actionLabel} </Button>) : (<Button onClick={onAction} loading={actionLoading} size="md" leftSection={actionIcon}> {actionLabel} </Button>))}
            {secondaryActionLabel && secondaryActionTo && (
              <Button component={Link} to={secondaryActionTo} size="md" variant="default" leftSection={secondaryActionIcon}>{secondaryActionLabel}</Button>
            )}
          </div>
        )}
      </div>
    )
  }
  const lines = (
    <>
      <Text className="empty-state-title">{title}</Text>
      {description && (<Muted maw={520}> {description} </Muted>)}
      {actionLabel &&
        (actionTo ? (<Button component={Link} to={actionTo} mt="sm" variant="default" size="sm"> {actionLabel} </Button>) : (<DefBtn onClick={onAction} loading={actionLoading} mt="sm" size="sm"> {actionLabel} </DefBtn>))}
    </>
  )
  const py = framed ? 'lg' : compact ? 'sm' : 'xl'
  const px = framed ? 'lg' : undefined
  if (mood) {
    return (
      <Group
        className="empty-state" data-compact={compact || undefined} data-framed={framed || undefined} gap={16} wrap="nowrap"
        align={description || actionLabel ? 'flex-start' : 'center'} py={py} px={px}
      >
        <span className="brand-mark empty-state-mark"> <IconBrandMark mood={mood} size={40} /> </span>
        <Stack align="flex-start" gap={4}> {lines} </Stack>
      </Group>
    )
  }
  return <Stack className="empty-state" data-compact={compact || undefined} data-framed={framed || undefined} align="flex-start" gap={4} py={py} px={px}>{lines}</Stack>
}

function ShelfArt({ addTo, icon: MiddleIcon }: { addTo?: string; icon: Icon }) {
  const lines = (<> <span className="empty-shelf-line" /> <span className="empty-shelf-line" /> </>)
  const middle = (<> <span className="empty-shelf-cover"> <span className="empty-shelf-plus"> <MiddleIcon size={24} /> </span> </span> {lines} </>)
  return (
    <div className="empty-shelf" aria-hidden>
      {[2, 1, 0, 1, 2].map((depth, i) =>
        depth === 0 && addTo ? (<Link key={i} to={addTo} tabIndex={-1} className="empty-shelf-slot" data-depth={depth}> {middle} </Link>) : (
          <div key={i} className="empty-shelf-slot" data-depth={depth}>{depth === 0 ? middle : <><span className="empty-shelf-cover" />{lines}</>}</div>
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
        <span className="empty-missing-mark"> <IconQuestionMark size={26} /> </span>
        {code && <span className="empty-missing-code">{code}</span>}
      </span>
    </div>
  )
}
