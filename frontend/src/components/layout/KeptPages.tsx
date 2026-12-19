import { Activity, memo, useLayoutEffect, useMemo, useState, type ComponentType, type ReactNode } from 'react'
import { MantineThemeProvider, type MantineThemeOverride, type PortalProps } from '@mantine/core'
import { matchPath, Route, Routes, useLocation, type Location } from 'react-router-dom'

type Key = 'home' | 'library' | 'discover'
interface Kept { paths: string[]; routes: ReactNode }

const KEYS: Key[] = ['home', 'library', 'discover']
const MAX_KEPT_PAGES = 2
const EmptyRoute = () => null
const matches = (kept: Kept, path: string) => kept.paths.some((pattern) => matchPath(pattern, path))

const KeptPage = memo(function KeptPage({ at, routes }: { at: Location; routes: ReactNode }) {
  return <Routes location={at}>{routes}</Routes>
})

/** Gives each kept page its own portal host on document.body, hidden when its Activity hides. */
function KeptSlot({ name, visible, at, routes }: { name: Key; visible: boolean; at: Location; routes: ReactNode }) {
  const [portalNode] = useState(() => {
    const el = document.createElement('div')
    el.setAttribute('data-portal', 'true')
    el.setAttribute('data-kept-portal', name)
    return el
  })

  useLayoutEffect(() => {
    const shared = document.querySelector('[data-mantine-shared-portal-node]')
    if (shared && shared.parentNode === document.body) document.body.insertBefore(portalNode, shared)
    else document.body.appendChild(portalNode)
    return () => portalNode.remove()
  }, [portalNode])

  useLayoutEffect(() => {
    portalNode.style.display = visible ? '' : 'none'
  }, [portalNode, visible])

  const portalTheme = useMemo<MantineThemeOverride>(
    () => ({ components: { Portal: { defaultProps: (): Partial<PortalProps> => ({ target: portalNode }) } } }),
    [portalNode],
  )

  return (
    <MantineThemeProvider theme={portalTheme}>
      <Activity mode={visible ? 'visible' : 'hidden'}>
        <KeptPage at={at} routes={routes} />
      </Activity>
    </MantineThemeProvider>
  )
}

export function KeptPages({
  homeEnabled,
  Home = EmptyRoute,
  Library = EmptyRoute,
  Discover,
}: {
  homeEnabled: boolean
  Home?: ComponentType
  Library?: ComponentType<{ scope?: 'archived' }>
  Discover: ComponentType
}) {
  const location = useLocation()
  const [kept, setKept] = useState<Partial<Record<Key, Location>>>({})
  const [order, setOrder] = useState<Key[]>([])
  const pages = useMemo<Record<Key, Kept>>(
    () => ({
      home: { paths: ['/home'], routes: <Route path="/home" element={<Home />} /> },
      library: {
        paths: ['/library', '/library/archived'],
        routes: (
          <>
            <Route path="/library" element={<Library />} />
            <Route path="/library/archived" element={<Library scope="archived" />} />
          </>
        ),
      },
      discover: { paths: ['/discover/:tab?'], routes: <Route path="/discover/:tab?" element={<Discover />} /> },
    }),
    [Home, Library, Discover],
  )
  const current = KEYS.find((key) => matches(pages[key], location.pathname) && (key !== 'home' || homeEnabled))
  if (current) {
    const nextOrder = order[order.length - 1] === current ? order : [...order.filter((k) => k !== current), current].slice(-MAX_KEPT_PAGES)
    if (kept[current] !== location || nextOrder !== order) {
      const nextKept: Partial<Record<Key, Location>> = {}
      for (const k of nextOrder) nextKept[k] = k === current ? location : kept[k]
      setKept(nextKept)
      if (nextOrder !== order) setOrder(nextOrder)
    }
  } else if (!homeEnabled && kept.home) {
    setKept({ ...kept, home: undefined })
    setOrder(order.filter((k) => k !== 'home'))
  }

  return KEYS.map((key) => {
    const at = key === current ? location : kept[key]
    return at ? <KeptSlot key={key} name={key} visible={key === current} at={at} routes={pages[key].routes} /> : null
  })
}
