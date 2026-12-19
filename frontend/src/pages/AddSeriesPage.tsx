import { useEffect } from 'react'
import { useLocation, useNavigate, useSearchParams } from 'react-router-dom'
import { useLingui } from '@lingui/react/macro'
import { useAuth } from '../auth/AuthProvider'
import { CatalogueBrowser, type CatalogueSeed } from '../components/CatalogueBrowser'
import { PageHeader } from '../components/ui/PageHeader'

export default function AddSeriesPage() {
  const { t } = useLingui()
  const [searchParams] = useSearchParams()
  const { can } = useAuth()
  const location = useLocation()
  const navigate = useNavigate()
  const seed = (location.state as { catalogueSeed?: CatalogueSeed } | null)?.catalogueSeed ?? null

  // Drop router seed once consumed so reload/back does not replay it over current browsing.
  useEffect(() => {
    if (seed) navigate(`${location.pathname}${location.search}`, { replace: true, state: null })
  }, [seed, navigate, location.pathname, location.search])

  return (
    <>
      <PageHeader title={can('AddSeries') ? t`Add series` : t`Request series`} />
      <CatalogueBrowser
        scope="discover"
        seededQuery={searchParams.get('q')}
        seededBrowse={seed}
        placeholder={t`Search by title, description, or by feel`}
      />
    </>
  )
}
