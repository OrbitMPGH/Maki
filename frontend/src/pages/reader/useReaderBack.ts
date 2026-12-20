import { useNavigate } from 'react-router-dom'
import { msg } from '@lingui/core/macro'
import { useLingui } from '@lingui/react/macro'
import { useLabel } from '../../i18n-context'
import { useBackTarget, type BackTarget } from '../../lib/navHistory'

export interface ReaderBack { to: string; onClick: BackTarget['onClick']; label: string; go: () => void }

export function useReaderBack(seriesId: number | undefined): ReaderBack {
  const { t } = useLingui()
  const label = useLabel()
  const navigate = useNavigate()
  const seriesPath = seriesId != null ? `/series/${seriesId}` : '/library'
  const target = useBackTarget({ to: seriesPath, label: msg`Library` })
  const toSeries = target.to.split('?')[0] === seriesPath
  const name = toSeries ? t`Back to series` : t`Back to ${label(target.label)}`
  const go = () => {
    let popped = false
    target.onClick({ preventDefault: () => { popped = true } })
    if (!popped) navigate(target.to)
  }
  return { to: target.to, onClick: target.onClick, label: name, go }
}
