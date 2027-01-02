import '../../styles/discover.css'
import { useCallback, useEffect, useState } from 'react'
import { useNavigate, useParams } from 'react-router-dom'
import { ActionIcon, Button, Group, Tabs } from '@mantine/core'
import { IconLayoutDashboard, IconRefresh } from '../../lib/icons'
import { useIsFetching } from '@tanstack/react-query'
import { Trans, useLingui } from '@lingui/react/macro'
import { useLayoutEditMode } from '../../components/layout/useLayoutEditMode'
import { useShortlistCount } from '../../api/shortlist'
import { CountIndicator } from '../../components/ui/CountIndicator'
import { Menu } from '../../components/ui/Menu'
import { PageHeader } from '../../components/ui/PageHeader'
import { SurfaceFrame } from '../../components/ui/SurfaceFrame'
import { TabStage } from '../../components/ui/TabStage'
import {
  DensityMenu,
  DensityMenuItems,
  ToolbarMenuButton,
  readStored,
  writeStored,
  useViewPrefs,
  type Density,
} from '../../components/ui/viewPrefs'
import { useTabPress } from '../../lib/tabStage'
import { usePhoneWidth } from '../../lib/phoneWidth'
import { whenIdle } from '../../lib/routePreload'
import { retryableLazy } from '../../lib/retryableLazy'
import { Tooltip } from '../../components/ui/Tooltip'
import { BrowseTab } from './BrowseTab'
import { RecommendedTab } from './RecommendedTab'
import { useExpandedRail } from './useExpandedRail'

const DENSITY_VALUES: readonly Density[] = ['compact', 'default', 'comfortable']

function migrateBrowseDensity() {
  try {
    if (localStorage.getItem('discover-density') !== null) return
    const old = readStored('discover-browse-density', DENSITY_VALUES, 'default')
    if (localStorage.getItem('discover-browse-density') === null) return
    writeStored('discover-density', old)
    localStorage.removeItem('discover-browse-density')
  } catch {
    /* storage unavailable: nothing to carry over */
  }
}

// Pulls in the charting library, which the Browse tab never needs.
const TasteTab = retryableLazy(() => import('./TasteTab').then((m) => ({ default: m.TasteTab })))
const ShortlistTab = retryableLazy(() => import('./ShortlistTab').then((m) => ({ default: m.ShortlistTab })))

type DiscoverTab = 'browse' | 'recommended' | 'taste' | 'shortlist'
const TAB_PATHS: Record<DiscoverTab, string> = {
  browse: '/discover',
  recommended: '/discover/recommended',
  taste: '/discover/taste',
  shortlist: '/discover/shortlist',
}

/**
 * Discover shell: three URL-synced tabs - catalogue Browse (default), Recommended, and the
 * reader's own taste profile.
 */
export default function DiscoverPage() {
  const { t } = useLingui()
  const { tab } = useParams()
  const navigate = useNavigate()
  const active: DiscoverTab =
    tab === 'recommended'
      ? 'recommended'
      : tab === 'taste'
        ? 'taste'
        : tab === 'shortlist'
          ? 'shortlist'
          : 'browse'
  const { data: shortlistCount } = useShortlistCount()

  // The rails are cached for an hour on both sides, so the only way back to a fresh catalogue is
  // this. It lives up here rather than in the tab so it can sit in the page header. The spinner
  // watches the tab's query rather than running its own, which would fetch the catalogue even with
  // every section that shows it switched off.
  const [refreshNonce, setRefreshNonce] = useState(0)
  const railsFetching = useIsFetching({ queryKey: ['discover-rails'] }) > 0
  const refreshRails = useCallback(() => setRefreshNonce((n) => n + 1), [])
  const { editing, enter: enterEditing, exit: exitEditing } = useLayoutEditMode(active === 'browse')

  // One view mode and density for Discover's two poster tabs, up here so the page header's menu
  // is the only control for it. Only one of the tabs is mounted at a time, so sharing the state is
  // safe.
  useState(migrateBrowseDensity)
  const viewPrefs = useViewPrefs('discover')
  // On a phone Recommended has its tools under the tabs: a second row up here moved the tabs on every switch.
  const phone = usePhoneWidth()
  const showTools = (active === 'browse' && !editing) || (active === 'recommended' && !phone)
  const [tabTools, setTabTools] = useState<HTMLDivElement | null>(null)
  const { expanded, expand, closeExpanded } = useExpandedRail()

  const [marked, press] = useTabPress(active)
  // Fetched once the page settles, so switching to either tab does not blank while its chunk loads.
  useEffect(
    () =>
      whenIdle(() => {
        TasteTab.preload()
        ShortlistTab.preload()
      }),
    [],
  )

  return (
    <SurfaceFrame width="full" pageStyle="editorial">
      {!expanded && (
        <PageHeader
          title={t`Discover`}
          actions={
            showTools ? (
              <Group gap="xs" wrap="wrap" justify="flex-end">
                <div ref={setTabTools} className="discover-tab-tools" />
                {active === 'browse' && (
                  <Button
                    visibleFrom="sm"
                    variant="default"
                    leftSection={<IconRefresh size={16} />}
                    loading={railsFetching}
                    onClick={refreshRails}
                  >
                    <Trans>Refresh picks</Trans>
                  </Button>
                )}
                {active === 'browse' && (
                  <Tooltip label={t`Refresh picks`}>
                    <ActionIcon
                      hiddenFrom="sm"
                      variant="default"
                      size="input-sm"
                      loading={railsFetching}
                      onClick={refreshRails}
                      aria-label={t`Refresh picks`}
                    >
                      <IconRefresh size={18} />
                    </ActionIcon>
                  </Tooltip>
                )}
                {/* Off Browse there is nothing to edit, so Density has its own button, not a "..." menu. */}
                {active === 'browse' ? (
                  <Menu position="bottom-end" withinPortal>
                    <Menu.Target>
                      <ToolbarMenuButton />
                    </Menu.Target>
                    <Menu.Dropdown>
                      <Menu.Item leftSection={<IconLayoutDashboard size={16} />} onClick={enterEditing}>
                        <Trans>Edit layout</Trans>
                      </Menu.Item>
                      <Menu.Divider />
                      <DensityMenuItems value={viewPrefs.density} onChange={viewPrefs.setDensity} />
                    </Menu.Dropdown>
                  </Menu>
                ) : (
                  <DensityMenu value={viewPrefs.density} onChange={viewPrefs.setDensity} />
                )}
              </Group>
            ) : undefined
          }
        />
      )}

      {!expanded && (
        <Tabs
          className="discover-page-tabs"
          value={marked}
          onChange={(v) => v && press(v, () => navigate(TAB_PATHS[v as DiscoverTab]))}
          variant="unstyled"
          classNames={{ list: 'series-tabs page-tabs', tab: 'series-tab' }}
        >
          <Tabs.List>
            <Tabs.Tab value="browse">
              <Trans>Browse</Trans>
            </Tabs.Tab>
            <Tabs.Tab value="recommended" disabled={editing}>
              <Trans>Recommended</Trans>
            </Tabs.Tab>
            <Tabs.Tab value="taste" disabled={editing} onPointerEnter={TasteTab.preload} onFocus={TasteTab.preload}>
              <Trans>Your taste</Trans>
            </Tabs.Tab>
            <Tabs.Tab value="shortlist" disabled={editing} onPointerEnter={ShortlistTab.preload} onFocus={ShortlistTab.preload}>
              <CountIndicator count={shortlistCount ?? 0} inline position="middle-end" offset={-14} withBorder={false}>
                <Trans>Shortlist</Trans>
              </CountIndicator>
            </Tabs.Tab>
          </Tabs.List>
        </Tabs>
      )}

      <TabStage value={active} again={expanded != null}>
        {active === 'recommended' ? (
          <RecommendedTab prefs={viewPrefs} toolsTarget={tabTools} />
        ) : active === 'taste' ? (
          <TasteTab />
        ) : active === 'shortlist' ? (
          <ShortlistTab />
        ) : (
          <BrowseTab
            refreshNonce={refreshNonce}
            onRefresh={refreshRails}
            density={viewPrefs}
            editing={editing}
            onExitEditing={exitEditing}
            expanded={expanded}
            onExpand={expand}
            onCloseExpanded={closeExpanded}
          />
        )}
      </TabStage>
    </SurfaceFrame>
  )
}
