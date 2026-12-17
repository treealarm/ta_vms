import { useCallback, useEffect, useState } from 'react'
import {
  Alert, Box, Button, Checkbox, Chip, CircularProgress, Dialog, DialogActions, DialogContent,
  DialogContentText, DialogTitle, FormControlLabel, IconButton, Paper, Stack, Table, TableBody,
  TableCell, TableHead, TableRow, TextField, Tooltip, Typography,
} from '@mui/material'
import DeleteIcon from '@mui/icons-material/Delete'
import LockResetIcon from '@mui/icons-material/LockReset'
import PersonAddIcon from '@mui/icons-material/PersonAdd'
import { useTranslation } from 'react-i18next'
import { useAppDispatch, useAppSelector } from '../store'
import {
  clearRealmUsersError, createRealmUser, deleteRealmUser, loadRealmRoles, loadRealmUsers,
  resetRealmUserPassword, setRealmUserRoles, type RealmUserDto,
} from '../store/realmUsersSlice'

// The server's rule (RealmUserRules.MinPasswordLength), checked here first.
const MIN_PASSWORD_LENGTH = 8
const ADMIN_ROLE = 'admin'

type PasswordProblem = 'tooShort' | 'sameAsUsername'
type TFunction = ReturnType<typeof useTranslation>['t']

function passwordProblem(password: string, username: string): PasswordProblem | null {
  if (password.length < MIN_PASSWORD_LENGTH) return 'tooShort'
  if (password.toLowerCase() === username.toLowerCase()) return 'sameAsUsername'
  return null
}

function passwordProblemMessage(problem: PasswordProblem | null, t: TFunction): string | null {
  if (problem === 'tooShort') return t('users.passwordTooShort', { min: MIN_PASSWORD_LENGTH })
  if (problem === 'sameAsUsername') return t('users.passwordSameAsUsername')
  return null
}

function toggleRole(selected: string[], role: string, checked: boolean): string[] {
  return checked
    ? [...selected.filter((name) => name !== role), role]
    : selected.filter((name) => name !== role)
}

function sameRoles(a: string[], b: string[]): boolean {
  return a.length === b.length && a.every((role) => b.includes(role))
}

/** Admin → System → Users: accounts of the current realm, their roles and passwords. */
export default function UsersAdminPanel() {
  const { t } = useTranslation()
  const dispatch = useAppDispatch()
  const users = useAppSelector((state) => state.realmUsers.users)
  const roles = useAppSelector((state) => state.realmUsers.roles)
  const loading = useAppSelector((state) => state.realmUsers.loading)
  const error = useAppSelector((state) => state.realmUsers.error)
  const [busy, setBusy] = useState(false)
  const [adding, setAdding] = useState(false)
  const [resetting, setResetting] = useState<string | null>(null)
  const [deleting, setDeleting] = useState<string | null>(null)

  useEffect(() => {
    void dispatch(loadRealmUsers())
    void dispatch(loadRealmRoles())
  }, [dispatch])

  const act = useCallback(async (action: () => Promise<boolean>): Promise<boolean> => {
    setBusy(true)
    try {
      const ok = await action()
      if (ok) await dispatch(loadRealmUsers())
      return ok
    } finally {
      setBusy(false)
    }
  }, [dispatch])

  const openAdd = () => {
    dispatch(clearRealmUsersError())
    setAdding(true)
  }
  const openReset = (username: string) => {
    dispatch(clearRealmUsersError())
    setResetting(username)
  }
  const openDelete = (username: string) => {
    dispatch(clearRealmUsersError())
    setDeleting(username)
  }

  const dialogOpen = adding || resetting !== null || deleting !== null

  return (
    <Paper sx={{ p: 3, overflow: 'auto' }}>
      <Box display="flex" alignItems="center" mb={2}>
        <Typography variant="h6" sx={{ flexGrow: 1 }}>{t('users.title')}</Typography>
        <Button startIcon={<PersonAddIcon />} variant="contained" disabled={busy} onClick={openAdd}>
          {t('users.addUser')}
        </Button>
      </Box>
      {!dialogOpen && error && (
        <Alert severity="error" sx={{ mb: 2 }} onClose={() => dispatch(clearRealmUsersError())}>
          {error}
        </Alert>
      )}
      {loading && (
        <Box display="flex" justifyContent="center" py={2}>
          <CircularProgress size={24} />
        </Box>
      )}
      <Table size="small">
        <TableHead>
          <TableRow>
            <TableCell>{t('common.user')}</TableCell>
            <TableCell>{t('users.roles')}</TableCell>
            <TableCell align="right" />
          </TableRow>
        </TableHead>
        <TableBody>
          {users.map((user) => (
            <UserRow
              key={JSON.stringify([user.username, roles, user.roles])}
              user={user}
              roles={roles}
              busy={busy || loading}
              onSaveRoles={(selected) => act(async () => {
                const result = await dispatch(setRealmUserRoles({ username: user.username, roles: selected }))
                return !setRealmUserRoles.rejected.match(result)
              })}
              onResetPassword={() => openReset(user.username)}
              onDelete={() => openDelete(user.username)}
            />
          ))}
        </TableBody>
      </Table>

      <AddUserDialog
        open={adding}
        roles={roles}
        busy={busy}
        error={error}
        onClose={() => setAdding(false)}
        onSubmit={(username, password, selectedRoles) => act(async () => {
          const result = await dispatch(createRealmUser({ username, password, roles: selectedRoles }))
          return !createRealmUser.rejected.match(result)
        })}
      />
      <ResetPasswordDialog
        username={resetting}
        busy={busy}
        error={error}
        onClose={() => setResetting(null)}
        onSubmit={(password) => act(async () => {
          const result = await dispatch(resetRealmUserPassword({ username: resetting ?? '', password }))
          return !resetRealmUserPassword.rejected.match(result)
        })}
      />
      <Dialog open={deleting !== null} onClose={() => setDeleting(null)}>
        <DialogTitle>{t('users.deleteTitle', { username: deleting ?? '' })}</DialogTitle>
        <DialogContent>
          {error && <Alert severity="error" sx={{ mb: 2 }}>{error}</Alert>}
          <DialogContentText>{t('users.deleteBody')}</DialogContentText>
        </DialogContent>
        <DialogActions>
          <Button onClick={() => setDeleting(null)} disabled={busy}>{t('common.cancel')}</Button>
          <Button
            color="error"
            variant="contained"
            disabled={busy}
            onClick={() => void act(async () => {
              const result = await dispatch(deleteRealmUser(deleting ?? ''))
              return !deleteRealmUser.rejected.match(result)
            }).then((ok) => { if (ok) setDeleting(null) })}
          >
            {t('common.delete')}
          </Button>
        </DialogActions>
      </Dialog>
    </Paper>
  )
}

function UserRow({ user, roles, busy, onSaveRoles, onResetPassword, onDelete }: {
  user: RealmUserDto
  roles: string[]
  busy: boolean
  onSaveRoles: (roles: string[]) => Promise<boolean>
  onResetPassword: () => void
  onDelete: () => void
}) {
  const { t } = useTranslation()
  const saved = roles.filter((role) => user.roles.includes(role))
  const [selected, setSelected] = useState<string[]>(saved)

  const dirty = !sameRoles(selected, saved)

  return (
    <TableRow>
      <TableCell>
        <Stack direction="row" spacing={1} alignItems="center">
          <Typography variant="body2">{user.username}</Typography>
          {user.isAdmin && <Chip size="small" color="primary" label={t('users.administrator')} />}
        </Stack>
      </TableCell>
      <TableCell>
        <Stack direction="row" spacing={0.5} alignItems="center" flexWrap="wrap" useFlexGap>
          {roles.map((role) => (
            <FormControlLabel
              key={role}
              control={(
                <Checkbox
                  size="small"
                  checked={selected.includes(role)}
                  disabled={busy}
                  onChange={(e) => setSelected((prev) => toggleRole(prev, role, e.target.checked))}
                />
              )}
              label={role === ADMIN_ROLE ? t('users.administrator') : role}
              sx={{ mr: 0.5 }}
            />
          ))}
          <Button
            size="small"
            variant="contained"
            disabled={busy || !dirty}
            onClick={() => void onSaveRoles(selected)}
          >
            {t('common.save')}
          </Button>
        </Stack>
      </TableCell>
      <TableCell align="right" sx={{ whiteSpace: 'nowrap' }}>
        <Tooltip title={t('users.resetPassword')}>
          <span>
            <IconButton
              size="small"
              disabled={busy}
              aria-label={t('users.resetPassword')}
              onClick={onResetPassword}
            >
              <LockResetIcon fontSize="small" />
            </IconButton>
          </span>
        </Tooltip>
        <Tooltip title={t('common.delete')}>
          <span>
            <IconButton
              size="small"
              disabled={busy}
              aria-label={t('common.delete')}
              onClick={onDelete}
            >
              <DeleteIcon fontSize="small" />
            </IconButton>
          </span>
        </Tooltip>
      </TableCell>
    </TableRow>
  )
}

function AddUserDialog({ open, roles, busy, error, onClose, onSubmit }: {
  open: boolean
  roles: string[]
  busy: boolean
  error: string | null
  onClose: () => void
  onSubmit: (username: string, password: string, roles: string[]) => Promise<boolean>
}) {
  const { t } = useTranslation()
  const [username, setUsername] = useState('')
  const [password, setPassword] = useState('')
  const [selected, setSelected] = useState<string[]>([])
  const [submitting, setSubmitting] = useState(false)

  useEffect(() => {
    if (open) {
      setUsername('')
      setPassword('')
      setSelected([])
      setSubmitting(false)
    }
  }, [open])

  const problem = password ? passwordProblem(password, username.trim()) : null
  const problemMessage = passwordProblemMessage(problem, t)

  const handleSubmit = async () => {
    setSubmitting(true)
    try {
      if (await onSubmit(username.trim(), password, selected)) onClose()
    } finally {
      setSubmitting(false)
    }
  }

  return (
    <Dialog open={open} onClose={onClose}>
      <DialogTitle>{t('users.addUser')}</DialogTitle>
      <DialogContent sx={{ display: 'flex', flexDirection: 'column', gap: 3, pt: '12px !important', minWidth: 360 }}>
        {error && <Alert severity="error">{error}</Alert>}
        <TextField
          label={t('users.username')}
          value={username}
          onChange={(e) => setUsername(e.target.value)}
          autoFocus
        />
        <TextField
          label={t('common.password')}
          type="password"
          value={password}
          onChange={(e) => setPassword(e.target.value)}
          error={problem !== null}
          helperText={problemMessage ?? t('users.passwordRule', { min: MIN_PASSWORD_LENGTH })}
        />
        <Box>
          <Typography variant="subtitle2" gutterBottom>{t('users.roles')}</Typography>
          <Stack direction="row" spacing={0.5} flexWrap="wrap" useFlexGap>
            {roles.map((role) => (
              <FormControlLabel
                key={role}
                control={(
                  <Checkbox
                    size="small"
                    checked={selected.includes(role)}
                    disabled={busy || submitting}
                    onChange={(e) => setSelected((prev) => toggleRole(prev, role, e.target.checked))}
                  />
                )}
                label={role === ADMIN_ROLE ? t('users.administrator') : role}
              />
            ))}
          </Stack>
          <Typography variant="caption" color="text.secondary">{t('users.defaultRoleHint')}</Typography>
        </Box>
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose} disabled={busy || submitting}>{t('common.cancel')}</Button>
        <Button
          variant="contained"
          disabled={!username.trim() || !password || problem !== null || busy || submitting}
          onClick={() => void handleSubmit()}
        >
          {t('common.add')}
        </Button>
      </DialogActions>
    </Dialog>
  )
}

function ResetPasswordDialog({ username, busy, error, onClose, onSubmit }: {
  username: string | null
  busy: boolean
  error: string | null
  onClose: () => void
  onSubmit: (password: string) => Promise<boolean>
}) {
  const { t } = useTranslation()
  const [password, setPassword] = useState('')
  const [submitting, setSubmitting] = useState(false)

  useEffect(() => {
    if (username !== null) {
      setPassword('')
      setSubmitting(false)
    }
  }, [username])

  const problem = password && username ? passwordProblem(password, username) : null
  const problemMessage = passwordProblemMessage(problem, t)

  const handleSubmit = async () => {
    if (!username) return
    setSubmitting(true)
    try {
      if (await onSubmit(password)) onClose()
    } finally {
      setSubmitting(false)
    }
  }

  return (
    <Dialog open={username !== null} onClose={onClose}>
      <DialogTitle>{t('users.resetPasswordTitle', { username: username ?? '' })}</DialogTitle>
      <DialogContent sx={{ display: 'flex', flexDirection: 'column', gap: 2, pt: '12px !important', minWidth: 360 }}>
        {error && <Alert severity="error">{error}</Alert>}
        <DialogContentText>{t('users.resetPasswordNotice')}</DialogContentText>
        <TextField
          fullWidth
          label={t('users.newPassword')}
          type="password"
          value={password}
          onChange={(e) => setPassword(e.target.value)}
          error={problem !== null}
          helperText={problemMessage ?? t('users.passwordRule', { min: MIN_PASSWORD_LENGTH })}
          autoFocus
        />
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose} disabled={busy || submitting}>{t('common.cancel')}</Button>
        <Button
          variant="contained"
          disabled={!password || problem !== null || busy || submitting}
          onClick={() => void handleSubmit()}
        >
          {t('users.reset')}
        </Button>
      </DialogActions>
    </Dialog>
  )
}
