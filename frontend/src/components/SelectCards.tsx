import { SimpleGrid, Text, UnstyledButton } from '@mantine/core'

export interface SelectCardOption<T extends string> {
  value: T
  title: string
  subtitle: string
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
  // Two-up below `xs`, otherwise a phone-width column squeezes every tile below its min-content width.
  cols = { base: 2, xs: options.length },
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
            disabled={disabled}
            onClick={() => {
              onChange(o.value)
            }}
            aria-pressed={active}
            style={{
              padding: '12px 14px',
              borderRadius: 'var(--radius-surface)',
              border: `1px solid ${active ? 'var(--brand)' : 'var(--border-control)'}`,
              background: active
                ? 'var(--surface-hover)'
                : inRange
                  ? 'color-mix(in srgb, var(--brand) 10%, transparent)'
                  : 'transparent',
              boxShadow: active ? '0 0 0 1px var(--brand)' : undefined,
              opacity: disabled && !active ? 0.6 : 1,
              cursor: disabled ? 'default' : 'pointer',
            }}
          >
            <Text size="sm" fw={active ? 700 : 600}>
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
