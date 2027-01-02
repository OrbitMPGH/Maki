import { type CSSProperties, type ReactNode, useLayoutEffect, useRef, useState } from 'react'
import { formatNumber } from '../../format'
import { DUR, EASE_CSS, EASE_MOVE_CSS, pacedMs } from '../../lib/motion'
import { reduceMotion } from '../../lib/a11yPrefs'

/**
 * The words on the pages. Everything with the class `rw-in` is moved by the player, along the same
 * line as the picture: `data-at` says when it comes and `data-len` how long that takes, both as
 * shares of the way to its page. Without them the lines come one after the other.
 */
interface Timed {
  at?: number
  len?: number
}
const timing = ({ at, len }: Timed) => ({ 'data-at': at, 'data-len': len })
const cls = (...names: (string | false | undefined)[]) => names.filter(Boolean).join(' ')

/** The column the words stand in. `z` is the size of its figure, in units of the stage. */
export function Column({ z, className, style, children }: { z?: number; className?: string; style?: CSSProperties; children: ReactNode }) {
  return (
    <div className={cls('rw-w', className)} style={{ ...style, '--z': z } as CSSProperties}>
      {children}
    </div>
  )
}

/** The one big number of a page. With `count` it runs up to it; `even` does so at the pace the picture sets. */
export function Figure({
  count,
  even,
  className,
  children,
  name,
  ...t
}: Timed & { count?: number; even?: boolean; className?: string; children?: ReactNode; name?: string }) {
  return (
    <b className={cls('rw-fig rw-in', className)} data-fit data-n={count} data-even={even || undefined} data-figure={name} {...timing(t)}>
      {children ?? (count === undefined ? null : formatNumber(count))}
    </b>
  )
}

/** What the number is. */
export function Heading({ children, className, ...t }: Timed & { children: ReactNode; className?: string }) {
  return (
    <h2 className={cls('rw-h rw-in', className)} {...timing(t)}>
      {children}
    </h2>
  )
}

/** A page whose words are the figure. */
export function Title({ children, className, ...t }: Timed & { children: ReactNode; className?: string }) {
  return (
    <h2 className={cls('rw-t rw-in', className)} data-fit {...timing(t)}>
      {children}
    </h2>
  )
}

export function Say({ children, ...t }: Timed & { children: ReactNode }) {
  return (
    <p className="rw-say rw-in" {...timing(t)}>
      {children}
    </p>
  )
}

/** Holds the words clear of the picture. */
export function Scrim({ kind, style, ...t }: Timed & { kind: string; style?: CSSProperties }) {
  return <div className={cls('rw-scrim rw-in rw-fade', kind)} style={style} {...timing(t)} />
}

/** Words that change while they are on screen: the old ones go, then the new ones come. */
export function Swap({ id, delay = 0, children }: { id: string | number; delay?: number; children: ReactNode }) {
  const ref = useRef<HTMLSpanElement>(null)
  const [shown, setShown] = useState({ id, children })
  const latest = useRef(children)
  latest.current = children
  // Kept past the effect: putting the new words in ends it, and they still have to come.
  const coming = useRef<Animation[]>([])
  useLayoutEffect(() => {
    if (shown.id === id) return
    const el = ref.current
    if (!el || reduceMotion()) {
      setShown({ id, children: latest.current })
      return
    }
    const from = getComputedStyle(el).opacity
    for (const animation of coming.current) animation.cancel()
    const out = el.animate([{ opacity: from }, { opacity: 0 }], { duration: pacedMs(DUR.fast), easing: EASE_MOVE_CSS, fill: 'forwards' })
    out.onfinish = () => {
      setShown({ id, children: latest.current })
      out.cancel()
      const timing = { duration: pacedMs(DUR.flight), delay: pacedMs(delay / 1000), fill: 'backwards' } as const
      coming.current = [
        el.animate([{ opacity: 0 }, { opacity: 1 }], { ...timing, easing: EASE_MOVE_CSS }),
        el.animate([{ transform: 'translateY(10px)' }, { transform: 'none' }], { ...timing, easing: EASE_CSS }),
      ]
    }
    return () => {
      out.onfinish = null
      out.cancel()
    }
  }, [id, shown.id, delay])
  return (
    <span ref={ref} className="rw-swap">
      {shown.id === id ? children : shown.children}
    </span>
  )
}

export function Choices<T extends string | number>({
  options,
  value,
  onPick,
  label,
  ...t
}: Timed & { options: { value: T; label: string }[]; value: T; onPick: (value: T) => void; label: string }) {
  if (options.length < 2) return null
  return (
    <div className="rw-choices rw-in" role="group" aria-label={label} {...timing(t)}>
      {options.map((o) => (
        <button key={o.value} type="button" aria-pressed={o.value === value} onClick={() => onPick(o.value)}>
          {o.label}
        </button>
      ))}
    </div>
  )
}

export function Actions({ children, ...t }: Timed & { children: ReactNode }) {
  return (
    <div className="rw-acts rw-in" {...timing(t)}>
      {children}
    </div>
  )
}

export function Action({ main, onClick, children, disabled }: { main?: boolean; onClick: () => void; children: ReactNode; disabled?: boolean }) {
  return (
    <button type="button" className={main ? 'rw-main' : 'rw-plain'} onClick={onClick} disabled={disabled}>
      {children}
    </button>
  )
}
