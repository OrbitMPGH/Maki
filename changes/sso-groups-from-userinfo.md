---
type: fix
section: Settings
---
Single sign-on now also reads groups, permissions and the verified email from the provider's UserInfo answer. With Authelia and others that keep them out of the ID token, people signed in without their admin rights or could not be matched by email.
