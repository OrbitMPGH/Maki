import { Hint } from '@/components/ui/Text'
import { SimpleGrid, Text, UnstyledButton } from '@mantine/core'

export interface SelectCardOption<T extends string> { value: T; title: string; subtitle: string }

export function SelectCards<T extends string>({ options, value, onChange, disabled, cols = { base: options.length % 2 === 0 ? 2 : 1, xs: options.length }, fillLeft = false }:  {
  options: SelectCardOption<T>[]; value: T; onChange: (value: T) => void; disabled?: boolean;
  cols?: number | Partial<Record<'base' | 'xs' | 'sm' | 'md' | 'lg' | 'xl', number>>; fillLeft: boolean;
})
{
  return (
    <SimpleGrid cols={cols} spacing="sm">
      {options.map((o, index) => {
        const active = value === o.value
        const selectedIndex = options.findIndex((opt) => opt.value === value)
        const inRange = fillLeft && index < selectedIndex
        return (
          <UnstyledButton
            key={o.value} className="select-card" disabled={disabled} onClick={() => { onChange(o.value) }} aria-pressed={active}
            data-active={active || undefined} data-included={inRange || undefined}
          >
            <Text size="sm" fw={active ? 700 : 600}> {o.title} </Text>
            <Hint mt={2}> {o.subtitle} </Hint>
          </UnstyledButton>
        )
      })}
    </SimpleGrid>
  )
}
