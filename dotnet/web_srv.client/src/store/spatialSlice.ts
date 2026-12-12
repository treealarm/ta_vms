import { type AnyAction, createAsyncThunk, createSlice } from '@reduxjs/toolkit'
import type {
  DevicePlacementDto,
  LandmarkDto,
  PlanCornersDto,
  SpaceDto,
} from '../dto/dtos'
import { enc, errorText, jsonRequest as json, requestJson } from '../api/requestJson'
import { refreshSpace } from './objectsSlice'

/** The maps endpoints answer errors the same way every other gRPC proxy does; the helper is
 *  shared with the map API so there is one error-unwrapping rule. */
export const spatialRequest = requestJson
export { errorText }

type SpatialState = {
  spaces: SpaceDto[]
  placements: DevicePlacementDto[]
  /** Landmarks are loaded per space, and only by administrators. */
  landmarksBySpace: Record<string, LandmarkDto[]>
  loaded: boolean
  /** Last failure, for the panel to show; cleared by the next success. */
  error: string | null
}

const initialState: SpatialState = {
  spaces: [],
  placements: [],
  landmarksBySpace: {},
  loaded: false,
  error: null,
}

export const loadSpaces = createAsyncThunk('spatial/loadSpaces', () =>
  spatialRequest<SpaceDto[]>('/api/spatial/spaces'))

/**
 * The parents whose pages a write leaves stale: a space created, deleted, renamed or put under
 * another parent changes what they list — a row in the tree, its footprint on the map. A view or a
 * footprint changed in place does neither, so saving what the map is looking at costs no re-read.
 *
 * A re-parented space keeps the numbers it has: the server does not recompute a footprint into the
 * new parent's frame, and nothing in the interface moves a space yet.
 */
export function parentsToRefresh(before: SpaceDto | undefined, after: SpaceDto | null): string[] {
  const parentChanged = (before?.parentId ?? null) !== (after?.parentId ?? null)
  const renamed = !!before && !!after && before.name !== after.name
  if (!parentChanged && !renamed) return []
  return [...new Set([before?.parentId, after?.parentId].filter((id): id is string => !!id))]
}

export const upsertSpace = createAsyncThunk('spatial/upsertSpace', async (dto: SpaceDto, api) => {
  const before = dto.id
    ? (api.getState() as { spatial: SpatialState }).spatial.spaces.find((s) => s.id === dto.id)
    : undefined
  const space = await spatialRequest<SpaceDto>('/api/spatial/spaces', json('PUT', dto))
  await api.dispatch(loadSpaces())
  const stale = parentsToRefresh(before, space)
  if (stale.length) await api.dispatch(refreshSpace(stale))
  return space
})

export const removeSpace = createAsyncThunk('spatial/removeSpace', async (spaceId: string, api) => {
  const before = (api.getState() as { spatial: SpatialState }).spatial.spaces.find((s) => s.id === spaceId)
  await spatialRequest(`/api/spatial/spaces/${enc(spaceId)}`, { method: 'DELETE' })
  await Promise.all([api.dispatch(loadSpaces()), api.dispatch(loadPlacements())])
  const stale = parentsToRefresh(before, null)
  if (stale.length) await api.dispatch(refreshSpace(stale))
})

export type PlanUpload = {
  spaceId: string
  file: Blob
  widthPx: number
  heightPx: number
  corners: PlanCornersDto
}

export const uploadSpacePlan = createAsyncThunk('spatial/uploadSpacePlan', async (u: PlanUpload, { dispatch }) => {
  const form = new FormData()
  form.append('file', u.file)
  form.append('widthPx', String(u.widthPx))
  form.append('heightPx', String(u.heightPx))
  form.append('tlLat', String(u.corners.topLeft.lat))
  form.append('tlLon', String(u.corners.topLeft.lon))
  form.append('trLat', String(u.corners.topRight.lat))
  form.append('trLon', String(u.corners.topRight.lon))
  form.append('blLat', String(u.corners.bottomLeft.lat))
  form.append('blLon', String(u.corners.bottomLeft.lon))
  const space = await spatialRequest<SpaceDto>(`/api/spatial/spaces/${enc(u.spaceId)}/plan`, { method: 'POST', body: form })
  await dispatch(loadSpaces())
  return space
})

export const setPlanCorners = createAsyncThunk(
  'spatial/setPlanCorners',
  async ({ spaceId, corners }: { spaceId: string; corners: PlanCornersDto }, { dispatch }) => {
    const space = await spatialRequest<SpaceDto>(`/api/spatial/spaces/${enc(spaceId)}/plan/corners`, json('PUT', corners))
    await dispatch(loadSpaces())
    return space
  },
)

export const removeSpacePlan = createAsyncThunk('spatial/removeSpacePlan', async (spaceId: string, { dispatch }) => {
  await spatialRequest(`/api/spatial/spaces/${enc(spaceId)}/plan`, { method: 'DELETE' })
  await dispatch(loadSpaces())
})

export const loadPlacements = createAsyncThunk('spatial/loadPlacements', () =>
  spatialRequest<DevicePlacementDto[]>('/api/spatial/placements'))

export const upsertPlacement = createAsyncThunk(
  'spatial/upsertPlacement',
  async (dto: DevicePlacementDto, { dispatch }) => {
    await spatialRequest(`/api/spatial/placements/${enc(dto.deviceId)}/${enc(dto.spaceId)}`, json('PUT', dto))
    // The answer carries the replica the write made, which the editor selects next.
    return await dispatch(loadPlacements()).unwrap()
  },
)

export const removePlacement = createAsyncThunk(
  'spatial/removePlacement',
  async ({ deviceId, spaceId }: { deviceId: string; spaceId: string }, { dispatch }) => {
    await spatialRequest(`/api/spatial/placements/${enc(deviceId)}/${enc(spaceId)}`, { method: 'DELETE' })
    await dispatch(loadPlacements())
  },
)

export const loadLandmarks = createAsyncThunk('spatial/loadLandmarks', async (spaceId: string) => ({
  spaceId,
  landmarks: await spatialRequest<LandmarkDto[]>(`/api/spatial/spaces/${enc(spaceId)}/landmarks`),
}))

export const upsertLandmark = createAsyncThunk('spatial/upsertLandmark', async (landmark: LandmarkDto, { dispatch }) => {
  const saved = await spatialRequest<LandmarkDto>('/api/spatial/landmarks', json('PUT', landmark))
  await dispatch(loadLandmarks(landmark.spaceId))
  return saved
})

export const removeLandmark = createAsyncThunk(
  'spatial/removeLandmark',
  async ({ spaceId, landmarkId }: { spaceId: string; landmarkId: string }, { dispatch }) => {
    await spatialRequest(`/api/spatial/landmarks/${enc(landmarkId)}`, { method: 'DELETE' })
    await dispatch(loadLandmarks(spaceId))
  },
)

const spatialSlice = createSlice({
  name: 'spatial',
  initialState,
  reducers: {
    clearSpatialError: (state) => { state.error = null },
  },
  extraReducers: (builder) => {
    builder
      .addCase(loadSpaces.fulfilled, (state, action) => {
        state.spaces = action.payload
        state.loaded = true
      })
      .addCase(loadPlacements.fulfilled, (state, action) => {
        state.placements = action.payload
      })
      .addCase(loadLandmarks.fulfilled, (state, action) => {
        state.landmarksBySpace[action.payload.spaceId] = action.payload.landmarks
      })
      .addMatcher(
        (action: AnyAction) => action.type.startsWith('spatial/') && action.type.endsWith('/fulfilled'),
        (state) => { state.error = null },
      )
      .addMatcher(
        (action: AnyAction) => action.type.startsWith('spatial/') && action.type.endsWith('/rejected'),
        (state, action: AnyAction) => { state.error = action.error?.message ?? 'Unknown error' },
      )
  },
})

export const { clearSpatialError } = spatialSlice.actions
export default spatialSlice.reducer
