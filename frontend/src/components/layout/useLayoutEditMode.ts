import { useCallback } from 'react'
import { useSearchParams } from 'react-router-dom'

export function useLayoutEditMode(allowed = true) {
  const [params, setParams] = useSearchParams()
  const setEdit = useCallback(
    (on: boolean) =>
      setParams(
        (prev) => {
          const next = new URLSearchParams(prev)
          if (on) next.set('edit', '1')
          else next.delete('edit')
          return next
        },
        { replace: true },
      ),
    [setParams],
  )
  return {
    editing: allowed && params.get('edit') === '1',
    enter: useCallback(() => setEdit(true), [setEdit]),
    exit: useCallback(() => setEdit(false), [setEdit]),
  }
}
