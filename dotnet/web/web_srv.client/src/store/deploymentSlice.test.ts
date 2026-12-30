import { describe, expect, it } from 'vitest'
import type { BackupStateDto, DeploymentDto, DeploymentNodeDto } from '../dto/dtos'
import reducer, {
  backupView, deploymentView, loadBackup, loadDeployment, loadNodes, saveBackup,
} from './deploymentSlice'

const REQUEST = 'request'
const SITE_ID = '11111111-1111-4111-8111-111111111111'
const ACTIVE_NODE = 'test-node'
const INACTIVE_NODE = 'imported'
const FAILURE = 'vmscfg down'
const ENROLLED_AT = '2026-12-29T10:00:00Z'

const deployment = (): DeploymentDto => ({
  product: 'TreeAlarm VMS',
  distributed: true,
  coreAddress: '',
  enrollmentOpen: false,
  machine: 'site-host',
  caFingerprint: null,
  siteId: SITE_ID,
  roles: ['site'],
  legacyJoin: false,
})

const node = (serverId: string, active: boolean): DeploymentNodeDto => ({
  serverId,
  name: serverId,
  address: '10.0.0.5',
  mediaMtx: false,
  configured: false,
  enrolledAt: ENROLLED_AT,
  status: 'unknown',
  active,
  configStatus: '',
  configDetail: '',
  configAuthorityGeneration: 0,
  configAppliedGeneration: 0,
  configConsumers: [],
})

const backup = (): BackupStateDto => ({
  enabled: false,
  periodDays: 7,
  targetPath: '',
  targetVerified: false,
  targetVerifiedAt: null,
  ready: false,
  executorState: 'unknown',
  executorDetail: '',
  executorCheckedAt: null,
  targetState: 'not_configured',
  targetDetail: '',
  targetCheckedAt: null,
  currentPeriodKey: '',
  lastSuccessPeriodKey: null,
  lastSuccessAt: null,
  lastSuccessBundlePath: null,
  lastAttemptPeriodKey: null,
  lastAttemptState: null,
  lastAttemptStartedAt: null,
  lastAttemptError: null,
  lastAttemptBarrierConfirmed: false,
})

const nodesLoaded = (nodes: DeploymentNodeDto[], state = reducer(undefined, loadDeployment.pending(REQUEST, undefined))) =>
  reducer(state, loadNodes.fulfilled(nodes, REQUEST, undefined))

const deploymentLoaded = (state = reducer(undefined, loadNodes.fulfilled([], REQUEST, undefined))) =>
  reducer(state, loadDeployment.fulfilled(deployment(), REQUEST, undefined))

describe('the deployment panel state', () => {
  it('never calls a store empty while the nodes read is still pending', () => {
    const pending = reducer(undefined, loadNodes.pending(REQUEST, undefined))
    const state = reducer(pending, loadDeployment.fulfilled(deployment(), REQUEST, undefined))

    const view = deploymentView(state)
    expect(view.loading).toBe(true)
    expect(view.error).toBeNull()
    expect(view.emptyStore).toBe(false)
  })

  it('settles the two independent reads in either order', () => {
    const nodesBeforeDeployment = reducer(
      reducer(undefined, loadNodes.fulfilled([], REQUEST, undefined)),
      loadDeployment.pending(REQUEST, undefined))
    expect(deploymentView(nodesBeforeDeployment).loading).toBe(true)
    expect(deploymentView(nodesBeforeDeployment).emptyStore).toBe(false)

    const deploymentBeforeNodes = reducer(
      reducer(undefined, loadDeployment.fulfilled(deployment(), REQUEST, undefined)),
      loadNodes.pending(REQUEST, undefined))
    expect(deploymentView(deploymentBeforeNodes).loading).toBe(true)
    expect(deploymentView(deploymentBeforeNodes).emptyStore).toBe(false)

    const settled = deploymentLoaded(
      reducer(undefined, loadNodes.fulfilled([], REQUEST, undefined)))
    expect(deploymentView(settled).loading).toBe(false)
    expect(deploymentView(settled).emptyStore).toBe(true)
  })

  it('reports a failed nodes read instead of an empty store, and recovers', () => {
    const failed = reducer(
      deploymentLoaded(),
      loadNodes.rejected(new Error(FAILURE), REQUEST, undefined))

    const view = deploymentView(failed)
    expect(view.loading).toBe(false)
    expect(view.error).toContain(FAILURE)
    expect(view.emptyStore).toBe(false)

    const recovered = reducer(failed, loadNodes.fulfilled([node(ACTIVE_NODE, true)], REQUEST, undefined))
    const after = deploymentView(recovered)
    expect(after.error).toBeNull()
    expect(after.emptyStore).toBe(false)
    expect(after.activeNodes.map((n) => n.serverId)).toEqual([ACTIVE_NODE])
  })

  it('keeps a failed deployment read separate from a successful node list', () => {
    const state = reducer(
      nodesLoaded([node(ACTIVE_NODE, true)], reducer(undefined, loadNodes.fulfilled([], REQUEST, undefined))),
      loadDeployment.rejected(new Error(FAILURE), REQUEST, undefined))

    const view = deploymentView(state)
    expect(view.loading).toBe(false)
    expect(view.error).toContain(FAILURE)
    expect(view.emptyStore).toBe(false)
    expect(view.activeNodes).toHaveLength(1)
  })

  it('shows zero active nodes as an empty store while listing registered inactive nodes', () => {
    const state = deploymentLoaded(nodesLoaded([node(INACTIVE_NODE, false)]))

    const view = deploymentView(state)
    expect(view.error).toBeNull()
    expect(view.activeNodes).toEqual([])
    expect(view.inactiveRegistered.map((n) => n.serverId)).toEqual([INACTIVE_NODE])
    expect(view.emptyStore).toBe(true)
  })

  it('does not report an empty store when an active node exists', () => {
    const state = deploymentLoaded(nodesLoaded([
      node(ACTIVE_NODE, true),
      node(INACTIVE_NODE, false),
    ]))

    const view = deploymentView(state)
    expect(view.activeNodes.map((n) => n.serverId)).toEqual([ACTIVE_NODE])
    expect(view.inactiveRegistered.map((n) => n.serverId)).toEqual([INACTIVE_NODE])
    expect(view.emptyStore).toBe(false)
  })

  it('keeps a backup read failure out of the node load state and action result', () => {
    const ready = deploymentLoaded(nodesLoaded([node(ACTIVE_NODE, true)]))
    const state = reducer(ready, loadBackup.rejected(new Error(FAILURE), REQUEST, undefined))

    expect(state.backupStatus).toBe('error')
    expect(state.backupError).toContain(FAILURE)
    expect(state.status).toBe('Ready')
    expect(deploymentView(state).error).toBeNull()
  })

  it('reports a successful backup reload without touching the node state', () => {
    const ready = deploymentLoaded(nodesLoaded([node(ACTIVE_NODE, true)]))
    const state = reducer(ready, loadBackup.fulfilled(backup(), REQUEST, undefined))

    expect(state.backup).toEqual(backup())
    expect(state.backupStatus).toBe('ready')
    expect(state.backupError).toBeNull()
    expect(deploymentView(state).emptyStore).toBe(false)
    // A save failure still sits in the action result the form shows.
    const refused = reducer(state, saveBackup.rejected(
      new Error('storage is not writable'), REQUEST, { enabled: false, periodDays: 7, targetPath: '' }))
    expect(refused.status).toContain('storage is not writable')
    expect(refused.isBusy).toBe(false)
    expect(refused.backupSaveError).toContain('storage is not writable')
    // The last known settings survive a refused save untouched, so the form keeps its input.
    expect(refused.backup).toEqual(backup())
    expect(refused.backupStatus).toBe('ready')

    const saved = reducer(refused, saveBackup.fulfilled(
      { ...backup(), enabled: true, targetPath: '/backups', ready: true },
      REQUEST, { enabled: true, periodDays: 7, targetPath: '/backups' }))
    expect(saved.backupSaveError).toBeNull()
    expect(saved.backup?.enabled).toBe(true)
  })

  it('distinguishes executor and target states and only enables when both are ready', () => {
    const ready = {
      ...backup(), executorState: 'ready', executorDetail: '', executorCheckedAt: ENROLLED_AT,
      targetState: 'verified', targetDetail: '', targetCheckedAt: ENROLLED_AT,
      targetPath: '/backups', targetVerified: true, targetVerifiedAt: ENROLLED_AT, ready: true,
    }
    expect(backupView(ready)).toEqual({
      executorKey: 'ready', targetKey: 'verified', ready: true, canEnable: true,
    })
    expect(backupView({ ...ready, executorState: 'unsupported', ready: false })).toMatchObject({
      executorKey: 'unsupported', targetKey: 'verified', ready: false, canEnable: false,
    })
    expect(backupView({ ...ready, executorState: 'not_configured', ready: false }).executorKey)
      .toBe('not_configured')
    expect(backupView({ ...ready, targetState: 'error', targetVerified: false, ready: false }))
      .toMatchObject({ executorKey: 'ready', targetKey: 'error', ready: false })
    expect(backupView({ ...ready, targetState: 'error', targetVerified: false, ready: false }).canEnable)
      .toBe(false)
    // An unknown future value is never shown as ready.
    expect(backupView({ ...ready, executorState: 'future' }).ready).toBe(false)
  })
})
