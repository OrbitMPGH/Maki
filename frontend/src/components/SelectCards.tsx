import type { CSSProperties } from 'react'
import { SimpleGrid, Text, UnstyledButton } from '@mantine/core'

export interface SelectCardOption<T extends string> {
  value: T
  title: string
  subtitle: string
  /** A colour token stem (`cr-safe`), worn while this tile is chosen or included. Default: the accent. */
  tone?: string
}

/**
 * Row of equal-width tiles for picking one of a small fixed set of options (embedding model,
 * content rating ceiling, ...). Shared so every picker in the app looks and behaves the same.
 */
export function SelectCards<T extends string>({
  options,
  value,
  onChange,
  disabled,
  // At most two-up below `xs`, otherwise a phone-width column squeezes every tile below its
  // min-content width. An odd count stacks one per row rather than leaving a lone half-width tile.
  cols = { base: options.length % 2 === 0 ? 2 : 1, xs: options.length },
  fillLeft = false,
}: {
  options: SelectCardOption<T>[]
  value: T
  onChange: (value: T) => void
  disabled?: boolean
  cols?: number | Partial<Record<'base' | 'xs' | 'sm' | 'md' | 'lg' | 'xl', number>>
  fillLeft: boolean
})
{
  return (
    <SimpleGrid cols={cols} spacing="sm">
      {options.map((o, index) => {
        const active = value === o.value
        const selectedIndex = options.findIndex((opt) => opt.value === value)
        // The options a ceiling also allows: a faint accent fill, so only the chosen card has the edge.
        const inRange = fillLeft && index < selectedIndex
        return (
          <UnstyledButton
            key={o.value}
            className="select-card"
            disabled={disabled}
            onClick={() => {
              onChange(o.value)
            }}
            aria-pressed={active}
            data-active={active || undefined}
            data-included={inRange || undefined}
            data-tone={o.tone}
            style={
              o.tone
                ? ({ '--select-tone': `var(--${o.tone})`, '--select-tone-soft': `var(--${o.tone}-soft)` } as CSSProperties)
                : undefined
            }
          >
            <Text size="sm" fw={active ? 700 : 600} className="select-card-title">
              {o.title}
            </Text>
            <Text size="xs" c="var(--ink-3)" mt={2}>
              {o.subtitle}
            </Text>
          </UnstyledButton>
        )
      })}
    </SimpleGrid>
  )
}
