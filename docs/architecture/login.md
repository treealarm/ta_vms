# Login: Keycloak everywhere, the standalone installs bring their own

> Moved out of `CLAUDE.md`. This is the full statement; the rule itself lives there.

## Login: Keycloak everywhere, the standalone installs bring their own

web_srv logs users in with Keycloak's password grant, server-side; the browser never talks to
Keycloak, so `KEYCLOAK_URL` only has to be reachable from web_srv. `KEYCLOAK_URL` empty still means
"no authentication at all", but no product deployment runs that way any more: both standalone
installs in `../ta_install` ship a Keycloak of their own and import its realm from
`../ta_install/init_files/keycloak/realm.json` on the first start. Dev runs against
multitenant_admin's, on `localhost:8080` from the services debugged on the host (F5).

- Realm roles are the whole model: `admin` sees and administers everything; anyone else sees the
  tree nodes granted to their `preferred_username` or one of their realm roles. Client roles are
  ignored.
- Rights live on the tree in VmsMap (`rights(object_id, subject, action)`, inherited downwards);
  VmsCfg no longer has permission tables of its own. web_srv's `RightsService` asks
  `GetEffectiveRights` for the signed-in user, caches the answer and drops it when VmsMap bumps
  `rights-version`; `[RequiresRight(...)]` is the attribute every action carries. The open/enforced
  switch is one value for the whole deployment, also on the tree.
- Realm users of the current realm are managed in the web UI under Admin → System → Users, by
  realm role `admin`: add and remove users, reset their password, change their realm role
  assignments from the roles already present in the realm. Realms and realm roles themselves are
  not created or deleted in VMS — they belong to the realm/keycloak provisioning. The old
  standalone `mt_admin` app is no longer part of the standalone delivery; the multi-tenant console
  remains for multi-tenant deployments.
- Nobody is made to change a password, the initial `admin`/`admin` included (user, 2026-10-22:
  whoever wants to changes it): administrators change their own via the view controls →
  `POST /api/auth/change-password`, proving the current password. Ordinary users cannot change
  their own password; an administrator resets it from Admin → System → Users. If a forced change is
  ever wanted back, it cannot be Keycloak's "temporary password" or required actions: Keycloak
  refuses the password grant for those ("Account is not fully set up"), so the user could never log
  in to change anything.
- The realm has no password policy (Keycloak would refuse to import `admin`/`admin` under one) and
  no required profile fields (a user without an email could not log in); web_srv only requires a
  new password to be non-empty.
- `[AllowAnonymous]` belongs on actions, never on a controller: on the class it overrides every
  `[Authorize]` inside, which is how `/api/auth/users` was once open to anyone.

## Site profile notes (plan 47b)

- For product installation profiles (`TAVMS_ROLE` set: `site`, `node`, `standalone`, `core`)
  `web_srv` refuses to start with an empty `KEYCLOAK_URL`; only the dev stack keeps the
  auth-disabled mode. An unreachable Keycloak never turns authentication or authorization off.
- A Site's Keycloak gets its own per-slot realm and two distinct generated secrets: the Keycloak
  master-realm bootstrap administrator (`KEYCLOAK_ADMIN_PASSWORD`, used by `web_srv` for user
  management) and the application realm's initial administrator user
  (`KEYCLOAK_REALM_ADMIN_PASSWORD`, substituted into the deployed `keycloak-realm.json`).
  The template's known `admin/admin` credential is never used by a new manifest Site. Keycloak
  imports the realm once (`--import-realm` or the guarded systemd import); restarting with a
  changed secret file does not re-seed or reset the existing realm.
- `admin` of Core and `admin` of a Site are different principals even when the login name matches;
  delegation between them arrives only with plan 47m.
- A Site is not a `space`: its map tree has its own coordinate system and rights, and a point on
  a global map (plan 47n) will be a link to the Site, not the Site as a tree object.
