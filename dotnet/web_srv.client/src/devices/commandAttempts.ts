import type { CommandAttempt, CommandAttemptOutcome } from './commandRetry'

/** What the panel shows for the last attempt: the adapter's answer, or why the call failed. */
export type CommandDisplay = {
  accepted: boolean
  error: string
  result?: Record<string, unknown> | null
}

export type CommandAttemptRecord = {
  attempt: CommandAttempt | null
  outcome: CommandAttemptOutcome | null
  display?: CommandDisplay
  updatedAt: number
}

// A lost response can arrive after the panel that sent it is gone, so the attempt identity cannot
// live in a component: it is keyed by (device, command) and shared by every mount of the card.
const records = new Map<string, CommandAttemptRecord>()

const StaleAfterMs = 24 * 60 * 60 * 1000

const keyOf = (deviceId: string, commandId: string): string =>
  JSON.stringify([deviceId, commandId])

/** The stored attempt for this device and command, or null when there is none. */
export function loadCommandRecord(
  deviceId: string,
  commandId: string,
): CommandAttemptRecord | null {
  return records.get(keyOf(deviceId, commandId)) ?? null
}

/** Store the attempt state; entries nobody has touched for a day are pruned. */
export function saveCommandRecord(
  deviceId: string,
  commandId: string,
  record: Omit<CommandAttemptRecord, 'updatedAt'>,
  now = Date.now(),
): void {
  records.set(keyOf(deviceId, commandId), { ...record, updatedAt: now })

  const deadline = now - StaleAfterMs
  for (const [key, entry] of records) {
    if (entry.updatedAt < deadline) records.delete(key)
  }
}
