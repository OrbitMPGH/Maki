import { useAuth } from '../../auth/AuthProvider'
import { RequestsAdmin } from './RequestsAdmin'
import { RequestsMember } from './RequestsMember'

export default function RequestsPage() {
  const { me, can } = useAuth()
  // One page must not turn into the other: its tab and its open window would be lost.
  if (!me) return null
  return can('Admin') ? <RequestsAdmin /> : <RequestsMember />
}
