import { type AnyAction, createAsyncThunk, createSlice } from '@reduxjs/toolkit'
import type { ApiResponseDto, BackupStateDto, DeploymentDto, DeploymentNodeDto, NodeBackupStateDto } from '../dto/dtos'
import { parseJson } from './api'

export type LoadStatus = 'idle' | 'loading' | 'ready' | 'error'

export type DeploymentState = {
  deployment: DeploymentDto | null
  deploymentStatus: LoadStatus
  deploymentError: string | null
  nodes: DeploymentNodeDto[]
  nodesStatus: LoadStatus
  nodesError: string | null
  backup: BackupStateDto | null
  backupStatus: LoadStatus
  backupError: string | null
  backupSaveError: string | null
  nodeBackups: Record<string, NodeBackupStateDto>
  nodeBackupStatus: Record<string, LoadStatus>
  nodeBackupError: Record<string, string | null>
  isBusy: boolean
  status: string
}

const initialState: DeploymentState = {
  deployment: null,
  deploymentStatus: 'idle',
  deploymentError: null,
  nodes: [],
  nodesStatus: 'idle',
  nodesError: null,
  backup: null,
  backupStatus: 'idle',
  backupError: null,
  backupSaveError: null,
  nodeBackups: {},
  nodeBackupStatus: {},
  nodeBackupError: {},
  isBusy: false,
  status: 'Ready',
}

function errorMessage(error: unknown): string {
  if (error && typeof error === 'object' && 'message' in error) {
    const message = (error as { message?: unknown }).message
    if (typeof message === 'string' && message.length > 0) return message
  }
  return 'Unknown error'
}

// The API answers a refusal as {"error": "..."}; that sentence is what the administrator has to
// act on (cameras still on the node, a name taken), so it is shown as it is.
const failure = async (response: Response): Promise<never> => {
  const text = await response.text()
  let message = text || response.statusText
  try { message = (JSON.parse(text) as { error?: string }).error ?? message } catch { /* not JSON */ }
  throw new Error(message)
}

export const loadDeployment = createAsyncThunk('deployment/load', async () => {
  const response = await fetch('/api/deployment')
  return parseJson<DeploymentDto>(response)
})

export const loadNodes = createAsyncThunk('deployment/loadNodes', async () => {
  const response = await fetch('/api/deployment/nodes')
  return parseJson<DeploymentNodeDto[]>(response)
})

export const loadBackup = createAsyncThunk('deployment/loadBackup', async () => {
  const response = await fetch('/api/deployment/backup')
  return parseJson<BackupStateDto>(response)
})

export const saveBackup = createAsyncThunk(
  'deployment/saveBackup',
  async (payload: { enabled: boolean; periodDays: number; targetPath: string }) => {
    const response = await fetch('/api/deployment/backup', {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload),
    })
    if (!response.ok) await failure(response)
    return response.json() as Promise<BackupStateDto>
  }
)

export const loadNodeBackup = createAsyncThunk(
  'deployment/loadNodeBackup',
  async (serverId: string) => {
    const response = await fetch(`/api/deployment/nodes/${encodeURIComponent(serverId)}/backup`)
    return parseJson<NodeBackupStateDto>(response)
  },
)

export const saveNodeBackup = createAsyncThunk(
  'deployment/saveNodeBackup',
  async (
    payload: { serverId: string; enabled: boolean; periodDays: number; targetPath: string },
    { rejectWithValue },
  ) => {
    const response = await fetch(
      `/api/deployment/nodes/${encodeURIComponent(payload.serverId)}/backup`,
      {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          enabled: payload.enabled,
          periodDays: payload.periodDays,
          targetPath: payload.targetPath,
        }),
      },
    )
    if (!response.ok) {
      try { await failure(response) } catch (error) {
        return rejectWithValue(errorMessage(error))
      }
    }
    return response.json() as Promise<NodeBackupStateDto>
  },
)

export const setEnrollmentOpen = createAsyncThunk('deployment/setEnrollment', async (open: boolean) => {
  const response = await fetch('/api/deployment/enrollment', {
    method: 'PUT',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ open }),
  })
  return parseJson<ApiResponseDto>(response)
})

export const removeNode = createAsyncThunk('deployment/remove', async (serverId: string) => {
  const response = await fetch(`/api/deployment/nodes/${encodeURIComponent(serverId)}`, { method: 'DELETE' })
  if (!response.ok) await failure(response)
  return (await response.json()) as ApiResponseDto
})

// Sets or clears the node's default MediaMTX destination (empty clears it). The server must be
// allowed on the node; a refusal keeps the message for the panel to show.
export const setNodeMediaMtxServer = createAsyncThunk(
  'deployment/setNodeMediaMtx',
  async (payload: { serverId: string; mediaMtxServerId: string }) => {
    const response = await fetch(
      `/api/deployment/nodes/${encodeURIComponent(payload.serverId)}/media-mtx`,
      {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ mediaMtxServerId: payload.mediaMtxServerId || null }),
      },
    )
    if (!response.ok) await failure(response)
    return (await response.json()) as ApiResponseDto
  }
)

// Registers the node and saves its package, node-<name>.tar.gz, as a download.
export const downloadNodePackage = createAsyncThunk(
  'deployment/package',
  async (payload: { name: string; address: string; mediaMtx: boolean }) => {
    const response = await fetch('/api/deployment/nodes/package', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload),
    })
    if (!response.ok) await failure(response)
    const url = URL.createObjectURL(await response.blob())
    const a = document.createElement('a')
    a.href = url
    a.download = `node-${payload.name}.tar.gz`
    a.click()
    URL.revokeObjectURL(url)
    return payload.name
  }
)

const deploymentSlice = createSlice({
  name: 'deployment',
  initialState,
  reducers: {},
  extraReducers: (builder) => {
    builder
      .addCase(loadDeployment.pending, (state) => {
        state.deploymentStatus = 'loading'
        state.deploymentError = null
      })
      .addCase(loadDeployment.fulfilled, (state, action) => {
        state.deployment = action.payload
        state.deploymentStatus = 'ready'
        state.deploymentError = null
      })
      .addCase(loadDeployment.rejected, (state, action) => {
        state.deploymentStatus = 'error'
        state.deploymentError = errorMessage(action.error)
      })
      .addCase(loadNodes.pending, (state) => {
        state.nodesStatus = 'loading'
        state.nodesError = null
      })
      .addCase(loadNodes.fulfilled, (state, action) => {
        state.nodes = action.payload
        state.nodesStatus = 'ready'
        state.nodesError = null
      })
      .addCase(loadNodes.rejected, (state, action) => {
        state.nodesStatus = 'error'
        state.nodesError = errorMessage(action.error)
      })
      .addCase(loadBackup.pending, (state) => {
        state.backupStatus = 'loading'
        state.backupError = null
      })
      .addCase(loadBackup.fulfilled, (state, action) => {
        state.backup = action.payload
        state.backupStatus = 'ready'
        state.backupError = null
      })
      .addCase(loadBackup.rejected, (state, action) => {
        state.backupStatus = 'error'
        state.backupError = errorMessage(action.error)
      })
      .addCase(saveBackup.pending, (state) => {
        state.backupSaveError = null
      })
      .addCase(saveBackup.fulfilled, (state, action) => {
        state.backup = action.payload
        state.backupStatus = 'ready'
        state.backupError = null
        state.backupSaveError = null
        state.status = 'Ready'
      })
      .addCase(saveBackup.rejected, (state, action) => {
        // A refused save keeps the form's input and the last known settings untouched.
        state.backupSaveError = errorMessage(action.error)
      })
      .addCase(loadNodeBackup.pending, (state, action) => {
        state.nodeBackupStatus[action.meta.arg] = 'loading'
        state.nodeBackupError[action.meta.arg] = null
      })
      .addCase(loadNodeBackup.fulfilled, (state, action) => {
        state.nodeBackups[action.payload.serverId] = action.payload
        state.nodeBackupStatus[action.payload.serverId] = 'ready'
        state.nodeBackupError[action.payload.serverId] = null
      })
      .addCase(loadNodeBackup.rejected, (state, action) => {
        state.nodeBackupStatus[action.meta.arg] = 'error'
        state.nodeBackupError[action.meta.arg] = errorMessage(action.error)
      })
      .addCase(saveNodeBackup.fulfilled, (state, action) => {
        state.nodeBackups[action.payload.serverId] = action.payload
        state.nodeBackupStatus[action.payload.serverId] = 'ready'
        state.nodeBackupError[action.payload.serverId] = null
      })
      .addCase(saveNodeBackup.rejected, (state, action) => {
        const serverId = action.meta.arg.serverId
        state.nodeBackupError[serverId] = typeof action.payload === 'string'
          ? action.payload
          : errorMessage(action.error)
      })
      .addCase(downloadNodePackage.fulfilled, (state, action) => {
        state.status = `OK: node-${action.payload}.tar.gz`
      })
      .addCase(setNodeMediaMtxServer.fulfilled, (state) => {
        state.status = 'Ready'
      })
      .addMatcher(
        (action: AnyAction) => isMutation(action) && action.type.endsWith('/pending'),
        (state) => { state.isBusy = true }
      )
      .addMatcher(
        (action: AnyAction) => isMutation(action) && action.type.endsWith('/fulfilled'),
        (state) => { state.isBusy = false }
      )
      .addMatcher(
        (action: AnyAction) => isMutation(action) && action.type.endsWith('/rejected'),
        (state, action: AnyAction) => {
          state.isBusy = false
          state.status = `Error: ${action.error?.message ?? 'Unknown error'}`
        }
      )
  },
})

// Mutations leave the action result in `status`; loads have their own status so a failed read is
// not mistaken for a failed save and the two loads can settle in any order.
const isMutation = (action: AnyAction): boolean =>
  action.type.startsWith('deployment/') && !action.type.startsWith('deployment/load')

export type DeploymentView = {
  loading: boolean
  error: string | null
  activeNodes: DeploymentNodeDto[]
  inactiveRegistered: DeploymentNodeDto[]
  emptyStore: boolean
}

// What the panel may honestly say from the two independent reads: still loading, failed, a valid
// store with no active node (while registered inactive nodes are still listed), or active nodes.
export const deploymentView = (state: DeploymentState): DeploymentView => {
  const loading = state.deploymentStatus === 'idle' || state.deploymentStatus === 'loading'
    || state.nodesStatus === 'idle' || state.nodesStatus === 'loading'
  const errors = [
    state.deploymentStatus === 'error' ? state.deploymentError ?? 'Unknown error' : null,
    state.nodesStatus === 'error' ? state.nodesError ?? 'Unknown error' : null,
  ].filter((value): value is string => value !== null)
  const error = errors.length > 0 ? errors.join('; ') : null
  const activeNodes = state.nodes.filter((node) => node.active)
  const inactiveRegistered = state.nodes.filter((node) => !node.active)
  const ready = state.deploymentStatus === 'ready' && state.nodesStatus === 'ready' && state.deployment !== null
  const emptyStore = ready && error === null && activeNodes.length === 0
  return { loading, error, activeNodes, inactiveRegistered, emptyStore }
}

// Known protocol vocabularies; an unknown value from a newer server is shown as unknown rather
// than silently treated as ready or verified.
const EXECUTOR_STATES = ['unknown', 'unsupported', 'not_configured', 'ready', 'error']
const TARGET_STATES = ['not_configured', 'unverified', 'verified', 'error']

export const backupExecutorKey = (state: string): string =>
  EXECUTOR_STATES.includes(state) ? state : 'unknown'

export const backupTargetKey = (state: string): string =>
  TARGET_STATES.includes(state) ? state : 'unverified'

export type BackupView = {
  executorKey: string
  targetKey: string
  ready: boolean
  canEnable: boolean
}

// The schedule may only be enabled when the executor is ready and this exact target path is
// verified by it; everything else is shown as its own state, never collapsed into ready.
export const backupView = (backup: BackupStateDto): BackupView => {
  const executorKey = backupExecutorKey(backup.executorState)
  const targetKey = backupTargetKey(backup.targetState)
  const ready = backup.ready && executorKey === 'ready' && targetKey === 'verified' && backup.targetVerified
  return { executorKey, targetKey, ready, canEnable: ready }
}

export default deploymentSlice.reducer
