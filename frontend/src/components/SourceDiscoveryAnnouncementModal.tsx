import '../styles/source-discovery-notice.css'
import { useEffect, useMemo, useState, type CSSProperties, type ReactNode } from 'react'
import { Button, Stack, Switch } from '@mantine/core'
import { useMediaQuery } from '@mantine/hooks'
import { Trans, useLingui } from '@lingui/react/macro'
import {
  useAnnouncements,
  useDownloadSettings,
  useSaveDownloadSettings,
  useSeenSourceDiscoveryAnnouncement,
  useSeries,
  useSources,
} from '../api/hooks'
import { IconDownload, IconLinkOff, IconQuestionMark, IconSearch } from '../lib/icons'
import { SOURCE_ICONS, SourceIcon } from '../sourceIcons'
import { ModalFooter, ModalHeading } from './ui/ModalShell'
import { Modal } from './ui/Modal'
import { ListError } from './ui/ListState'
import { MODAL_SIZE } from './ui/modalSizes'
import { Thumb } from './ui/Thumb'
import { LightBadge } from './series/lightMantine'

/** Drawn when the instance has too few sources of its own on, or the list has not loaded. */
const FALLBACK_SOURCES = ['mangadex', 'webtoons', 'weebcentral', 'mangafire', 'asura', 'mangapill', 'flamecomics']

/** Its icon is black on nothing, which disappears on a dark tile this small. */
const HARD_TO_SEE = 'mangaplus'

/** How many sources the lens finds on each cover, left to right. */
const FOUND = [1, 2, 1, 2, 1]
/** The cover whose last find is the doubtful one the second point is about. */
const DOUBTFUL = 1

/**
 * The feature acted out: a lens passes over the library's oldest series once and sources land on
 * them as it goes by. Decoration only, so it is hidden from assistive tech.
 */
function DiscoveryScene({ on }: { on: boolean }) {
  const slots = useMediaQuery('(max-width: 30em)', false, { getInitialValueInEffect: false }) ? 3 : 5
  const { data: series } = useSeries()
  const { data: sources } = useSources()

  const covers = useMemo(
    () =>
      (series ?? [])
        .filter((s) => s.coverUrl && !s.archivedAt)
        .sort((a, b) => a.added.localeCompare(b.added))
        .slice(0, 5),
    [series],
  )
  const icons = useMemo(() => {
    const own = (sources ?? []).filter((s) => s.enabled && SOURCE_ICONS[s.name] && s.name !== HARD_TO_SEE).map((s) => s.name)
    return [...new Set([...own, ...FALLBACK_SOURCES])]
  }, [sources])

  return (
    <div className="sdn-scene" data-off={on ? undefined : ''} aria-hidden="true">
      <div className="sdn-track" style={{ '--sdn-slots': slots } as CSSProperties}>
        {Array.from({ length: slots }, (_, slot) => {
          const first = FOUND.slice(0, slot).reduce((sum, n) => sum + n, 0)
          return (
            <div key={slot} className="sdn-slot" style={{ '--sdn-slot': slot } as CSSProperties}>
              <Thumb className="sdn-cover" size="lg" src={covers[slot]?.coverUrl} />
              <div className="sdn-finds">
                {Array.from({ length: FOUND[slot] }, (_, n) => (
                  <span key={n} className="sdn-find" style={{ '--sdn-n': n } as CSSProperties}>
                    <SourceIcon name={icons[(first + n) % icons.length]} size={32} />
                    {slot === DOUBTFUL && n === FOUND[slot] - 1 && (
                      <span className="sdn-doubt">
                        <IconQuestionMark size={10} />
                      </span>
                    )}
                  </span>
                ))}
              </div>
            </div>
          )
        })}
        <div className="sdn-lens-path">
          <span className="sdn-lens">
            <IconSearch size={22} />
          </span>
        </div>
      </div>
    </div>
  )
}

function Point({ tone, icon, title, children }: { tone: 'info' | 'warn'; icon: ReactNode; title: ReactNode; children: ReactNode }) {
  return (
    <li className="sdn-point">
      <span className="sdn-point-icon" data-tone={tone} aria-hidden="true">
        {icon}
      </span>
      <div>
        <div className="sdn-point-title">{title}</div>
        <div className="sdn-point-text">{children}</div>
      </div>
    </li>
  )
}

/**
 * Warns an admin who upgraded that Maki now matches series already in the library to sources, so
 * unexpected downloads and the odd wrong match are no surprise, with the off switch right there.
 *
 * Shown once per admin, gated by the server exactly like `LanguageAnnouncementModal`. Waits for the
 * older notices to be dismissed so nobody gets two stacked dialogs.
 */
export default function SourceDiscoveryAnnouncementModal() {
  const { t } = useLingui()
  const { data: announcements } = useAnnouncements()
  const download = useDownloadSettings()
  const save = useSaveDownloadSettings()
  const seen = useSeenSourceDiscoveryAnnouncement()

  // Latched for the same reason as the language modal: a language pick clears the query cache.
  const [open, setOpen] = useState(false)
  const [decided, setDecided] = useState(false)
  const settingsPending = download.isPending
  useEffect(() => {
    if (decided || settingsPending || !announcements || announcements.language || announcements.appearance) return
    setDecided(true)
    setOpen(announcements.sourceDiscovery)
  }, [announcements, decided, settingsPending])

  // The value being saved, so the switch answers at once and falls back to the stored one on failure.
  const on = (save.isPending ? save.variables?.sourceDiscovery : undefined) ?? download.data?.sourceDiscovery ?? true

  // The label the series page puts on these sources.
  const foundLater = t`Found later`

  // Closing is for good, so it waits for the switch: a failed save has to be seen and tried again.
  const close = () => {
    if (save.isPending) return
    setOpen(false)
    seen.mutate()
  }

  return (
    <Modal
      opened={open}
      onClose={close}
      title={<ModalHeading title={t`Maki now finds new sources for your library`} />}
      size={MODAL_SIZE.default}
    >
      <Stack gap="lg">
        <DiscoveryScene on={on} />

        <ul className="sdn-points">
          <Point tone="info" icon={<IconDownload size={18} />} title={<Trans>Expect extra downloads at first</Trans>}>
            <Trans>Chapters Maki didn't know about yet can download on their own.</Trans>
          </Point>
          <Point tone="warn" icon={<IconLinkOff size={18} />} title={<Trans>A few matches may be wrong</Trans>}>
            <Trans>
              Look for{' '}
              <LightBadge color="var(--neutral)" className="sdn-badge">
                {foundLater}
              </LightBadge>{' '}
              on a series. Remove a wrong one and Maki won't link it again.
            </Trans>
          </Point>
        </ul>

        {download.data ? (
          <div className="sdn-switch">
            <Switch
              label={t`Look for new sources`}
              description={
                on
                  ? t`Checks a few series on each site every half hour.`
                  : t`Off. You can turn it back on in Settings, Downloads.`
              }
              checked={on}
              onChange={(e) => save.mutate({ sourceDiscovery: e.currentTarget.checked })}
            />
          </div>
        ) : (
          <ListError
            title={t`Couldn't load the setting`}
            error={download.error}
            onRetry={() => download.refetch()}
            retrying={download.isFetching}
          />
        )}

        <ModalFooter>
          <Button onClick={close} loading={save.isPending} data-autofocus>
            <Trans>Got it</Trans>
          </Button>
        </ModalFooter>
      </Stack>
    </Modal>
  )
}
