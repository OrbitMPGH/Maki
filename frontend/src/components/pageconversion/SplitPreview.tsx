import '../../styles/page-conversion.css'
import { useState, type ReactNode } from 'react'
import { Box, Button, Group, Skeleton, Stack, Text } from '@mantine/core'
import { useDebouncedValue } from '@mantine/hooks'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { ApiError } from '../../api/client'
import { errorText } from '../../api/errorText'
import { usePageSplitPreview, usePreviewPage } from '../../api/pageConversion'
import { formatNumber } from '../../format'
import { EmptyState } from '../ui/EmptyState'
import { ListError, listState } from '../ui/ListState'
import { Note } from '../ui/Note'

const HEIGHT_DEBOUNCE_MS = 400
const STRIP_WIDTH = 140
const VIEW_HEIGHT = 420

/**
 * The library's tallest page at a narrow width, scrollable, with a line where each cut would go, so
 * the admin can see the cuts land in the gutters between panels.
 */
export function SplitPreview({ height }: { height: number }) {
  const { t } = useLingui()
  const [settled] = useDebouncedValue(height, HEIGHT_DEBOUNCE_MS)
  const preview = usePageSplitPreview(settled)
  // Where the strip is scrolled to, for the strip it was measured on: a new strip starts at its top.
  const [view, setView] = useState({ key: '', top: 0, height: VIEW_HEIGHT - 2 })
  const data = preview.data
  const image = usePreviewPage(
    data
      ? { fileId: data.sample.fileId, page: data.sample.page, format: 'webp', stop: 'high', pngLossless: false, original: true }
      : null,
  )

  // The server answers 404 when the library has no archive to take a page from.
  const noPage = !data && preview.error instanceof ApiError && preview.error.status === 404
  const phase = noPage ? 'empty' : listState(preview)

  if (phase === 'pending') {
    return (
      <StripBeside strip={<Skeleton height={VIEW_HEIGHT} width={STRIP_WIDTH} radius="sm" />}>
        <Skeleton h={14} w={180} radius="sm" />
        <Skeleton h={14} w={220} radius="sm" />
        <Skeleton h={14} w={160} radius="sm" />
      </StripBeside>
    )
  }
  if (phase === 'empty' || phase === 'offline' || phase === 'error' || !data) {
    return (
      <StripBeside
        strip={
          <Box
            w={STRIP_WIDTH + 2}
            h={VIEW_HEIGHT}
            style={{
              border: '1px dashed var(--border-strong)',
              borderRadius: 'var(--mantine-radius-sm)',
              background: 'var(--surface-sunken)',
            }}
          />
        }
      >
        {phase === 'error' ? (
          <ListError title={t`Couldn't load the preview`} error={preview.error} onRetry={preview.refetch} />
        ) : phase === 'offline' ? (
          <EmptyState compact title={t`Not available offline`} />
        ) : (
          <EmptyState
            compact
            mood="asleep"
            title={t`No page to preview yet.`}
            description={t`The preview uses the tallest page in your library.`}
          />
        )}
      </StripBeside>
    )
  }

  const { seriesTitle, chapterLabel } = data.sample
  const pageNumber = data.sample.page + 1
  const pageHeight = formatNumber(data.height)
  const pieces = data.cuts.length + 1
  const scaled = (STRIP_WIDTH * data.height) / data.width
  const overflows = scaled > VIEW_HEIGHT
  const stripKey = `${data.sample.fileId}:${data.sample.page}:${data.height}`
  const seen = view.key === stripKey ? view : { top: 0, height: VIEW_HEIGHT - 2 }
  const cutsBelow = data.cuts.filter((cut) => (cut / data.height) * scaled > seen.top + seen.height).length

  return (
    <Group align="flex-start" gap="md" wrap="nowrap">
      <Stack gap={4} w={STRIP_WIDTH + 2} style={{ flexShrink: 0 }}>
        <Box
          key={stripKey}
          aria-label={t`Tallest page with its cuts`}
          role="group"
          onScroll={(event) => {
            const box = event.currentTarget
            setView({ key: stripKey, top: box.scrollTop, height: box.clientHeight })
          }}
          style={{
            width: STRIP_WIDTH + 2,
            maxHeight: VIEW_HEIGHT,
            overflowY: 'auto',
            flexShrink: 0,
            border: '1px solid var(--border)',
            borderRadius: 'var(--mantine-radius-sm)',
            background: 'var(--surface-sunken)',
            opacity: preview.isPlaceholderData ? 0.6 : 1,
          }}
        >
          <Box pos="relative" w={STRIP_WIDTH} h={scaled}>
            {!image.data && !image.isError && (
              <Skeleton pos="absolute" inset={0} h="100%" radius={0} aria-hidden />
            )}
            {image.data && (
              <img
                src={image.data.url}
                alt={t`Tallest page`}
                width={STRIP_WIDTH}
                height={scaled}
                style={{ display: 'block', width: STRIP_WIDTH, height: scaled }}
              />
            )}
            {data.cuts.map((cut, i) => (
              <Box
                key={cut}
                data-testid="split-cut"
                pos="absolute"
                left={0}
                right={0}
                style={{
                  top: `${(cut / data.height) * 100}%`,
                  borderTop: '2px dashed var(--brand)',
                }}
              >
                <Text
                  size="xs"
                  fw={600}
                  px={4}
                  style={{ position: 'absolute', right: 2, top: 2, background: 'var(--surface)', color: 'var(--brand-fg)', borderRadius: 'var(--mantine-radius-xs)' }}
                >
                  {i + 2}
                </Text>
              </Box>
            ))}
          </Box>
        </Box>
        {overflows && (
          // Held while hidden, so scrolling to the last cut does not move the panel.
          <Text size="xs" c="var(--ink-3)" ta="center" style={{ visibility: cutsBelow > 0 ? 'visible' : 'hidden' }}>
            <Plural value={cutsBelow} one="# more cut below" other="# more cuts below" />
          </Text>
        )}
      </Stack>
      <Stack gap={4}>
        <Text size="sm" fw={600}>
          {seriesTitle}
        </Text>
        <Text size="sm" c="var(--ink-3)">
          <Trans>
            {chapterLabel}, page {pageNumber}, {pageHeight} px tall
          </Trans>
        </Text>
        <Text size="sm">
          {data.cuts.length === 0 ? (
            <Trans>Stays one page at this height.</Trans>
          ) : (
            <Plural value={pieces} one="Becomes # page." other="Becomes # pages. Each dashed line is a cut." />
          )}
        </Text>
        {image.isError && !image.data && (
          <Note
            tone="danger"
            role="alert"
            action={
              <Button size="xs" variant="subtle" onClick={() => void image.refetch()}>
                <Trans>Retry</Trans>
              </Button>
            }
          >
            <Trans>Couldn't load the page image.</Trans> {errorText(image.error)}
          </Note>
        )}
      </Stack>
    </Group>
  )
}

/** The strip's place and the text column beside it, held while there is no page to show. */
function StripBeside({ strip, children }: { strip: ReactNode; children: ReactNode }) {
  return (
    <Group align="flex-start" gap="md" wrap="nowrap">
      <Box style={{ flexShrink: 0 }} aria-hidden>
        {strip}
      </Box>
      <Stack gap={8} style={{ flex: 1, minWidth: 0 }}>
        {children}
      </Stack>
    </Group>
  )
}
