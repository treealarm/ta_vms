import type { CameraStreamDto, RecordingProfileDto } from '../../dto/dtos'

export type StreamDraftInput = {
  /** The stream being edited, or null for a new one. */
  initial: CameraStreamDto | null
  /** What the name field holds; only a new stream reads it. */
  name: string
  path: string
  profileToken: string
  webRtc: boolean
  disabled: boolean
  recordable: boolean
  declaredWidth: number
  declaredHeight: number
  recordingProfile?: RecordingProfileDto
}

/**
 * The row a stream form would save. A new stream without a name has nothing to save yet, so it
 * yields null; an existing one keeps the name it was opened under, which the field refuses to
 * change. `disabled: false` is omitted because the wire form treats its absence as enabled.
 */
export function buildStreamDraft(input: StreamDraftInput): CameraStreamDto | null {
  const streamName = input.initial ? input.initial.streamName : input.name.trim()
  if (!streamName) return null
  return {
    streamName,
    path: input.path,
    profileToken: input.profileToken,
    webRtc: input.webRtc,
    disabled: input.disabled || undefined,
    recordable: input.recordable,
    declaredWidth: input.declaredWidth,
    declaredHeight: input.declaredHeight,
    recordingProfile: input.recordingProfile,
  }
}
