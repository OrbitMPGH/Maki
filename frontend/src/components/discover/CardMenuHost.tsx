import { lazy, useState, useSyncExternalStore } from 'react'
import { LazyOverlay } from '../LazyOverlay'
import { cardMenu } from './cardPress'

const load = () => lazy(() => import('./CardMenu'))

/** The app's one menu for the cards of titles you don't have. Mounted once, beside the tips. */
export function CardMenuHost() {
  const target = useSyncExternalStore(cardMenu.subscribe, cardMenu.get)
  // A chunk that failed to load is asked for again on the next press.
  const [{ Menu }, setMenu] = useState(() => ({ Menu: load() }))
  // What it was about stays while it closes.
  const [last, setLast] = useState(target)
  if (target && target !== last) setLast(target)
  return (
    <LazyOverlay
      open={target != null}
      onFailed={() => {
        setMenu({ Menu: load() })
        cardMenu.close()
      }}
    >
      {(committed, onExited) => last && <Menu target={last} opened={committed && target != null} onExited={onExited} />}
    </LazyOverlay>
  )
}
