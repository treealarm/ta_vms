import { describe, expect, it } from 'vitest'
import type { CameraStreamDto, RecordingProfileDto } from '../../dto/dtos'
import { buildStreamDraft } from './streamDraft'

const profile: RecordingProfileDto = {
  id: 'profile-1',
  name: 'continuous',
  mode: 'continuous',
  preRecordSeconds: 0,
  postRecordSeconds: 0,
  segmentSeconds: 60,
  isOverridePreset: false,
  isBuiltin: false,
}

const existing: CameraStreamDto = {
  streamName: 'main',
  path: '',
  profileToken: 'Profile_1',
  webRtc: true,
}

describe('the stream draft', () => {
  it('has nothing to save until a new stream has a name', () => {
    expect(buildStreamDraft({
      initial: null, name: '  ', path: '', profileToken: '', webRtc: true,
      disabled: false, recordable: true, declaredWidth: 0, declaredHeight: 0,
    })).toBeNull()
  })

  it('trims a new name and carries the form choices', () => {
    expect(buildStreamDraft({
      initial: null,
      name: '  sub  ',
      path: '/clips/sub',
      profileToken: 'Profile_2',
      webRtc: false,
      disabled: false,
      recordable: false,
      declaredWidth: 1920,
      declaredHeight: 1080,
      recordingProfile: profile,
    })).toEqual({
      streamName: 'sub',
      path: '/clips/sub',
      profileToken: 'Profile_2',
      webRtc: false,
      disabled: undefined,
      recordable: false,
      declaredWidth: 1920,
      declaredHeight: 1080,
      recordingProfile: profile,
    })
  })

  it('keeps an edited stream under the name it was opened with', () => {
    expect(buildStreamDraft({
      initial: existing,
      name: 'renamed in a corrupt form',
      path: '/clips/main',
      profileToken: 'Profile_1',
      webRtc: true,
      disabled: true,
      recordable: true,
      declaredWidth: 0,
      declaredHeight: 0,
    })).toMatchObject({ streamName: 'main', disabled: true, path: '/clips/main' })
  })
})
