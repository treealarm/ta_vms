/** The status line of a trash row: only a device still in the trash can be restored. */
export function trashStatusKey(status: string): string {
  return status === 'deleting'
    ? 'devices.trash.status.deleting'
    : 'devices.trash.status.trashed'
}

export function canRestoreFromTrash(status: string): boolean {
  return status === 'trashed'
}

/** Only a device still in the trash can be permanently deleted. */
export function canPurgeFromTrash(status: string): boolean {
  return status === 'trashed'
}
