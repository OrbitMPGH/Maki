import { ActionIcon, Button, Group, ScrollArea, Stack, Text } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { useGrabRelease } from '../api/hooks'
import { confirmedChaptersText, releaseCoverageText, useBlockDirectRelease, volumeCount, type DirectReleaseDto } from '../api/directReleases'
import { PROPOSAL_REASON_LABELS } from '../api/upgrades'
import { formatBytes, formatDate } from '../format'
import { useLabel } from '../i18n-context'
import { IconBan, IconDownload, IconRestore } from '../lib/icons'
import { notifications } from '../lib/toast'
import { HoverTooltip } from './series/HoverTooltip'
import { LightBadge } from './series/lightMantine'
import { StatusDot } from './ui/StatusDot'

/** The volume archives one linked source hosts, each downloaded whole. In the Sources table's details row. */
export function SourceReleases({ seriesId, releases }: { seriesId: number; releases: DirectReleaseDto[] }) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const grab = useGrabRelease()
  const block = useBlockDirectRelease(seriesId)
  const covered = confirmedChaptersText(releases)
  const total = volumeCount(releases)
  const inLibrary = volumeCount(releases.filter((r) => r.imported))
  const summary = [covered, inLibrary > 0 ? t`${inLibrary} of ${total} in your library` : null].filter((s) => s !== null)
  const languages = new Set(releases.map((r) => r.language)).size

  return (
    <Stack gap={6}>
      <Group gap={8} align="baseline">
        <Text size="xs" fw={600}>
          <Trans>Volumes</Trans>
        </Text>
        {summary.length > 0 && (
          <Text size="xs" c="var(--ink-3)" className="tnum">
            {summary.join(' · ')}
          </Text>
        )}
      </Group>
      <ScrollArea.Autosize mah={320} type="auto" offsetScrollbars="present">
        <ul className="source-releases">
          {releases.map((r) => {
            const { guid, title, size, uploadedAt, contents, queued, imported, blocked } = r
            const coverage = releaseCoverageText(r)
            const facts = [
              languages > 1 ? r.language.toUpperCase() : null,
              size === null ? null : formatBytes(size),
              uploadedAt === null ? null : formatDate(uploadedAt),
              contents === 'unread' ? t`chapters not read yet` : null,
              contents === 'noMarkers' ? t`chapters unknown` : null,
            ].filter((f) => f !== null)
            return (
              <li key={guid} data-blocked={blocked || undefined}>
                <Stack gap={2} miw={0} style={{ flex: 1 }}>
                  <Group gap={6} style={{ rowGap: 4 }}>
                    <Text size="sm" fw={600} className="tnum">
                      {coverage ?? title}
                    </Text>
                    {queued ? (
                      <StatusDot tone="info" live>
                        <Trans>In the queue</Trans>
                      </StatusDot>
                    ) : imported ? (
                      <StatusDot tone="ok">
                        <Trans>In your library</Trans>
                      </StatusDot>
                    ) : null}
                    {blocked && (
                      <HoverTooltip label={t`Maki won't grab this release on its own. You can still grab it here.`} maw={260}>
                        <LightBadge color="var(--neutral)" tabIndex={0}>
                          <Trans>Blocked</Trans>
                        </LightBadge>
                      </HoverTooltip>
                    )}
                    {contents === 'ambiguous' && (
                      <LightBadge color="var(--warn)">{renderLabel(PROPOSAL_REASON_LABELS.contents_ambiguous)}</LightBadge>
                    )}
                  </Group>
                  <Text size="xs" c="var(--ink-3)" style={{ overflowWrap: 'anywhere' }}>
                    {[coverage === null ? null : title, ...facts].filter((f) => f !== null).join(' · ')}
                  </Text>
                </Stack>
                <Group gap={4} wrap="nowrap">
                  <Button
                    size="compact-sm"
                    variant="subtle"
                    leftSection={<IconDownload size={16} />}
                    loading={grab.isPending && grab.variables?.release.guid === guid}
                    disabled={queued || grab.isPending}
                    aria-label={t`Grab ${title}`}
                    onClick={() =>
                      grab.mutate(
                        { seriesId, release: { guid } },
                        {
                          onSuccess: () =>
                            notifications.show({ message: t`Added to the queue: ${title}`, color: 'var(--ok)' }),
                        },
                      )
                    }
                  >
                    <Trans>Grab</Trans>
                  </Button>
                  <HoverTooltip label={blocked ? t`Unblock` : t`Block`}>
                    <ActionIcon
                      variant="subtle"
                      color="var(--neutral)"
                      loading={block.isPending && block.variables?.guid === guid}
                      aria-label={blocked ? t`Unblock ${title}` : t`Block ${title}`}
                      onClick={() => block.mutate({ guid, blocked: !blocked })}
                    >
                      {blocked ? <IconRestore size={16} /> : <IconBan size={16} />}
                    </ActionIcon>
                  </HoverTooltip>
                </Group>
              </li>
            )
          })}
        </ul>
      </ScrollArea.Autosize>
    </Stack>
  )
}
