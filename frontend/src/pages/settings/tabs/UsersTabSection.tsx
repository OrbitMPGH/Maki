import { OidcSection, SecuritySection, SignInPageSection } from '../../../components/settings/SecuritySection'
import { UsersSection } from '../../../components/settings/UsersSection'

export default function UsersTabSection({ id }: { id: string }) {
  switch (id) {
    case 'users':
      return <UsersSection />
    case 'security':
      return <SecuritySection />
    case 'signin-page':
      return <SignInPageSection />
    case 'oidc':
      return <OidcSection />
    default:
      return null
  }
}
