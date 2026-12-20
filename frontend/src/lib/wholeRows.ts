import { useMatches } from '@mantine/core'

export const CATALOGUE_PAGE = 40

export function useWholeRows<T>(items: T[], cols: Record<string, number>, page: number): T[] {
  const columns = useMatches(cols)
  if (items.length < page || items.length <= columns) return items
  return items.slice(0, items.length - (items.length % columns))
}
