import { useRef, useState, type DragEvent, type ReactNode } from 'react'
import { ActionIcon, Divider, Group, Stack, Switch, Text } from '@mantine/core'
import { IconChevronDown, IconChevronUp, IconGripVertical } from '../lib/icons'
import { useLingui } from '@lingui/react/macro'
import { announce } from '../lib/announce'
import { useReorderFocus } from '../lib/reorder'

interface PriorityListProps {
  items: string[]; disabled: string[]; onChange: (order: string[], disabled: string[]) => void; renderLabel: (id: string) => string;
  renderExtra?: (id: string) => ReactNode; toggleLabel: (id: string) => string; renderAction?: (id: string, label: string) => ReactNode;
  dense?: boolean;
}

export function PriorityList({ items, disabled, onChange, renderLabel, renderExtra, toggleLabel, renderAction, dense }: PriorityListProps) {
  const { t } = useLingui()
  const moveButton = useReorderFocus()
  const [dragFromIndex, setDragFromIndex] = useState<number | null>(null)
  const [hoverIndex, setHoverIndex] = useState<number | null>(null)
  const [rowHeight, setRowHeight] = useState(0)
  const containerRef = useRef<HTMLDivElement>(null)
  function handleContainerDragOver(e: DragEvent) {
    e.preventDefault()
    if (dragFromIndex === null || !containerRef.current || rowHeight === 0) return
    const rect = containerRef.current.getBoundingClientRect()
    const rawIndex = Math.floor((e.clientY - rect.top) / rowHeight)
    const clamped = Math.min(Math.max(rawIndex, 0), items.length - 1)
    setHoverIndex(clamped)
  }
  function commitDrag(e: DragEvent) {
    e.preventDefault()
    if (dragFromIndex !== null && hoverIndex !== null && dragFromIndex !== hoverIndex) {
      const next = [...items]
      const [moved] = next.splice(dragFromIndex, 1)
      next.splice(hoverIndex, 0, moved)
      onChange(next, disabled)
    }
    endDrag()
  }
  function endDrag() { setDragFromIndex(null); setHoverIndex(null) }
  function move(index: number, delta: number, label: string) {
    const next = [...items]
    const [moved] = next.splice(index, 1)
    next.splice(index + delta, 0, moved)
    onChange(next, disabled)
    const position = index + delta + 1
    const total = next.length
    announce(t`${label} moved to position ${position} of ${total}`)
  }
  function toggle(id: string, on: boolean) { onChange(items, on ? disabled.filter((n) => n !== id) : [...disabled, id]) }
  return (
    <Stack gap={0} mb={dense ? 0 : 'md'} ref={containerRef} onDragOver={handleContainerDragOver} onDrop={commitDrag}>
      {items.map((id, i) => {
        let shift = 0
        if (dragFromIndex !== null && hoverIndex !== null && i !== dragFromIndex) {
          if (dragFromIndex < hoverIndex && i > dragFromIndex && i <= hoverIndex) shift = -1
          else if (dragFromIndex > hoverIndex && i >= hoverIndex && i < dragFromIndex) shift = 1
        }
        const label = renderLabel(id)
        return (
          <div
            key={id} className="priority-row"
            style={{
              position: 'relative', transform: shift ? `translateY(${shift * rowHeight}px)` : undefined, transition: 'transform var(--dur-base) var(--ease)',
              pointerEvents: dragFromIndex !== null && i !== dragFromIndex ? 'none' : undefined,
            }}
          >
            <Group
              justify="space-between" align="center" wrap="nowrap" py={dense ? 8 : 12} px={4} draggable
              onDragStart={(e) => {
                const original = e.currentTarget
                const clone = original.cloneNode(true) as HTMLElement
                clone.style.position = 'fixed'
                clone.style.top = '-9999px'
                clone.style.left = '-9999px'
                clone.style.width = `${original.offsetWidth}px`
                clone.style.pointerEvents = 'none'
                document.body.appendChild(clone)
                e.dataTransfer.setDragImage(clone, e.nativeEvent.offsetX, e.nativeEvent.offsetY)
                setTimeout(() => document.body.removeChild(clone), 0)
                setDragFromIndex(i)
                setHoverIndex(i)
                setRowHeight(original.getBoundingClientRect().height)
              }}
              onDragEnd={endDrag} style={{ cursor: 'grab', borderRadius: 'var(--mantine-radius-xs)', opacity: dragFromIndex === i ? 0 : 1 }}
            >
              <Group gap="sm" wrap="nowrap" miw={0} style={{ flex: 1 }}>
                <IconGripVertical size={16} opacity={0.5} style={{ flexShrink: 0 }} />
                <Text size="sm" c="var(--ink-3)" w={20} style={{ flexShrink: 0 }}> {i + 1} </Text>
                <Group gap="xs" miw={0} style={{ rowGap: 4 }}>
                  <Text size="sm" fw={500} truncate miw={0} maw="100%" c={disabled.includes(id) ? 'var(--ink-3)' : undefined}> {label} </Text>
                  {renderExtra?.(id)}
                </Group>
              </Group>
              <Group gap={4} wrap="nowrap">
                <span className="priority-moves">
                  <ActionIcon variant="subtle" color="var(--neutral)" aria-label={t`Move ${label} up`} {...moveButton(`${id}:up`, i === 0, () => move(i, -1, label))} draggable={false}>
                    <IconChevronUp size={16} />
                  </ActionIcon>
                  <ActionIcon
                    variant="subtle" color="var(--neutral)" aria-label={t`Move ${label} down`}
                    {...moveButton(`${id}:down`, i === items.length - 1, () => move(i, 1, label))} draggable={false}
                  >
                    <IconChevronDown size={16} />
                  </ActionIcon>
                </span>
                {renderAction ? (renderAction(id, label)) : (
                  <Switch
                    size="xs" checked={!disabled.includes(id)} onChange={(e) => toggle(id, e.currentTarget.checked)}
                    aria-label={toggleLabel(id)} onMouseDown={(e) => e.stopPropagation()} draggable={false}
                  />
                )}
              </Group>
            </Group>
            {i < items.length - 1 && <Divider />}
          </div>
        )
      })}
    </Stack>
  )
}
