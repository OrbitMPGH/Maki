import { useState, type ReactNode } from 'react'
import { Drawer, Popover } from '@mantine/core'
import { useLingui } from '@lingui/react/macro'
import { usePhoneSheet } from '../notes/phone'
import { RatingPanel } from './RatingPanel'
import { ModalHeading } from '../ui/ModalShell'

const PANEL_WIDTH = 384
type PanelProps = Parameters<typeof RatingPanel>[0]

export function RatingPanelOpener({ target, panel, zIndex }:  { target: (toggle: () => void, opened: boolean) => ReactNode; panel: PanelProps; zIndex?: number }) {
  const { t } = useLingui()
  const phone = usePhoneSheet()
  const [opened, setOpened] = useState(false)
  const toggle = () => setOpened((o) => !o)
  const body = <RatingPanel {...panel} />
  return phone ? (
    <>
      {target(toggle, opened)}
      <Drawer
        opened={opened} onClose={() => setOpened(false)} position="bottom" size="auto" zIndex={zIndex}
        title={<ModalHeading title={t`Your rating`} />} classNames={{ content: 'rating-panel-drawer', body: 'rating-panel-sheet' }}
      >
        {body}
      </Drawer>
    </>
  ) : (
    <Popover opened={opened} onChange={setOpened} position="bottom-start" width={PANEL_WIDTH} withArrow trapFocus returnFocus zIndex={zIndex}>
      <Popover.Target>{target(toggle, opened)}</Popover.Target>
      <Popover.Dropdown maw="calc(100vw - 1.5rem)">{body}</Popover.Dropdown>
    </Popover>
  )
}
