import { configureStore } from '@reduxjs/toolkit'
import { useDispatch, useSelector, type TypedUseSelectorHook } from 'react-redux'
import authReducer from './authSlice'
import liveReducer from './liveSlice'
import fsReducer from './fsSlice'
import logsReducer from './logSlice'
import entityStateReducer from './entityStateSlice'
import storageReducer from './storageSlice'
import scheduleReducer from './scheduleSlice'
import mediaMtxReducer from './mediaMtxSlice'
import deploymentReducer from './deploymentSlice'
import monitorsReducer from './monitorsSlice'
import monitorUiReducer from './monitorUiSlice'
import wallPlaybackReducer from './wallPlaybackSlice'
import wallCoverageReducer from './wallCoverageSlice'
import wallEventsReducer from './wallEventsSlice'
import frontendConfigReducer from './frontendConfigSlice'
import edgeArchiveReducer from './edgeArchiveSlice'
import spatialReducer from './spatialSlice'
import objectsReducer from './objectsSlice'
import statesReducer from './statesSlice'
import eventsReducer from './eventsSlice'
import alarmsReducer from './alarmsSlice'
import contextStatesReducer from './contextStatesSlice'
import contextAlarmsReducer from './contextAlarmsSlice'
import levelsReducer from './levelsSlice'
import searchReducer from './searchSlice'
import tracksReducer from './tracksSlice'
import diagramsReducer from './diagramsSlice'
import mapEditsReducer from './mapEditsSlice'
import rightsReducer from './rightsSlice'
import realmUsersReducer from './realmUsersSlice'

export const store = configureStore({
  reducer: {
    auth: authReducer,
    live: liveReducer,
    fs: fsReducer,
    logs: logsReducer,
    entityState: entityStateReducer,
    storage: storageReducer,
    schedule: scheduleReducer,
    mediaMtx: mediaMtxReducer,
    deployment: deploymentReducer,
    monitors: monitorsReducer,
    monitorUi: monitorUiReducer,
    wallPlayback: wallPlaybackReducer,
    wallCoverage: wallCoverageReducer,
    wallEvents: wallEventsReducer,
    frontendConfig: frontendConfigReducer,
    edgeArchive: edgeArchiveReducer,
    spatial: spatialReducer,
    objects: objectsReducer,
    states: statesReducer,
    events: eventsReducer,
    alarms: alarmsReducer,
    contextStates: contextStatesReducer,
    contextAlarms: contextAlarmsReducer,
    levels: levelsReducer,
    search: searchReducer,
    tracks: tracksReducer,
    diagrams: diagramsReducer,
    mapEdits: mapEditsReducer,
    rights: rightsReducer,
    realmUsers: realmUsersReducer,
  }
})

export type RootState = ReturnType<typeof store.getState>
export type AppDispatch = typeof store.dispatch

export const useAppDispatch = () => useDispatch<AppDispatch>()
export const useAppSelector: TypedUseSelectorHook<RootState> = useSelector

/** Returns the camera's display name, falling back to cameraId when name is absent. */
export function useCameraName(cameraId: string | null | undefined): string {
  return useAppSelector((s) =>
    cameraId ? (s.live.cameraStatesById[cameraId]?.name || cameraId) : ''
  )
}
