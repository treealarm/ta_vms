import { createAsyncThunk, createSlice } from '@reduxjs/toolkit'
import { jsonRequest, requestJson } from '../api/requestJson'

export type RealmUserDto = {
  username: string
  isAdmin: boolean | null
  roles: string[]
}

type RealmUsersState = {
  users: RealmUserDto[]
  roles: string[]
  loading: boolean
  error: string | null
}

const initialState: RealmUsersState = {
  users: [],
  roles: [],
  loading: false,
  error: null,
}

export const loadRealmUsers = createAsyncThunk('realmUsers/loadUsers', () =>
  requestJson<RealmUserDto[]>('/api/admin/users'))

export const loadRealmRoles = createAsyncThunk('realmUsers/loadRoles', () =>
  requestJson<string[]>('/api/admin/roles'))

export const createRealmUser = createAsyncThunk(
  'realmUsers/create',
  async (payload: { username: string; password: string; roles: string[] }) => {
    await requestJson<void>('/api/admin/users', jsonRequest('POST', payload))
  },
)

export const deleteRealmUser = createAsyncThunk('realmUsers/delete', async (username: string) => {
  await requestJson<void>(`/api/admin/users/${encodeURIComponent(username)}`, { method: 'DELETE' })
})

export const resetRealmUserPassword = createAsyncThunk(
  'realmUsers/resetPassword',
  async (payload: { username: string; password: string }) => {
    await requestJson<void>(
      `/api/admin/users/${encodeURIComponent(payload.username)}/password`,
      jsonRequest('POST', { password: payload.password }),
    )
  },
)

export const setRealmUserRoles = createAsyncThunk(
  'realmUsers/setRoles',
  async (payload: { username: string; roles: string[] }) => {
    await requestJson<void>(
      `/api/admin/users/${encodeURIComponent(payload.username)}/roles`,
      jsonRequest('PUT', { roles: payload.roles }),
    )
  },
)

const realmUsersSlice = createSlice({
  name: 'realmUsers',
  initialState,
  reducers: {
    clearRealmUsersError(state) {
      state.error = null
    },
  },
  extraReducers: (builder) => {
    builder
      .addCase(loadRealmUsers.pending, (state) => {
        state.loading = true
        state.error = null
      })
      .addCase(loadRealmUsers.fulfilled, (state, action) => {
        state.loading = false
        state.users = action.payload
      })
      .addCase(loadRealmUsers.rejected, (state, action) => {
        state.loading = false
        state.error = action.error.message ?? 'Failed to load users'
      })
      .addCase(loadRealmRoles.pending, (state) => {
        state.error = null
      })
      .addCase(loadRealmRoles.fulfilled, (state, action) => {
        state.roles = action.payload
      })
      .addCase(loadRealmRoles.rejected, (state, action) => {
        state.error = action.error.message ?? 'Failed to load roles'
      })
      .addCase(createRealmUser.pending, (state) => {
        state.error = null
      })
      .addCase(createRealmUser.rejected, (state, action) => {
        state.error = action.error.message ?? 'The user was not created'
      })
      .addCase(deleteRealmUser.pending, (state) => {
        state.error = null
      })
      .addCase(deleteRealmUser.rejected, (state, action) => {
        state.error = action.error.message ?? 'The user was not deleted'
      })
      .addCase(resetRealmUserPassword.pending, (state) => {
        state.error = null
      })
      .addCase(resetRealmUserPassword.rejected, (state, action) => {
        state.error = action.error.message ?? 'The password was not reset'
      })
      .addCase(setRealmUserRoles.pending, (state) => {
        state.error = null
      })
      .addCase(setRealmUserRoles.rejected, (state, action) => {
        state.error = action.error.message ?? 'The roles were not saved'
      })
  },
})

export const { clearRealmUsersError } = realmUsersSlice.actions
export default realmUsersSlice.reducer
