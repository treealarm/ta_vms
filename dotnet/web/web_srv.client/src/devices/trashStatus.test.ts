import { describe, expect, it } from 'vitest'
import { canPurgeFromTrash, canRestoreFromTrash, trashStatusKey } from './trashStatus'

describe('trash rows', () => {
  it('offers restore only while the device is still in the trash', () => {
    expect(canRestoreFromTrash('trashed')).toBe(true)
    expect(canRestoreFromTrash('deleting')).toBe(false)
  })

  it('offers permanent deletion only while the device is still in the trash', () => {
    expect(canPurgeFromTrash('trashed')).toBe(true)
    expect(canPurgeFromTrash('deleting')).toBe(false)
  })

  it('names each status for the row label', () => {
    expect(trashStatusKey('trashed')).toBe('devices.trash.status.trashed')
    expect(trashStatusKey('deleting')).toBe('devices.trash.status.deleting')
  })
})
