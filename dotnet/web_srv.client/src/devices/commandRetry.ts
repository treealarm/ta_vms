/**
 * When a repeated command keeps its request_id. The adapter deduplicates by (device_id,
 * request_id), so the id must survive exactly the attempts whose outcome is unknown — a transport
 * error, a timeout, or a 503 — and must change once the attempt has a definite answer. Changing the
 * command or its parameters is a different request and gets a new id.
 *
 * The adapter's guarantee is bounded: it keeps the result for at least five minutes. The id is
 * therefore reused only inside that window; after it the adapter may have forgotten the attempt,
 * and a repeat is a new command.
 */
export type CommandAttemptOutcome =
  | 'accepted'
  | 'rejected'
  | 'error'
  | 'timeout'
  | 'transport'

export type CommandAttempt = {
  requestId: string
  commandId: string
  paramsKey: string
  /** When this request_id was first sent; the adapter's deduplication window starts here. */
  createdAt: number
}

/** The minimum the adapter contract promises to remember a (device_id, request_id). */
export const DeduplicationWindowMs = 5 * 60 * 1000

/** A stable key for a flat parameter object, independent of key order. */
export function paramsKey(params: Record<string, unknown>): string {
  return JSON.stringify(
    Object.keys(params).sort().map((key) => [key, params[key]]),
  )
}

/** True while the attempt may or may not have been performed by the adapter. */
export function isUnresolved(outcome: CommandAttemptOutcome | null): boolean {
  return outcome === null
    || outcome === 'timeout'
    || outcome === 'transport'
    || outcome === 'error'
}

/** True once the adapter is no longer obligated to remember this request_id. */
export function isDeduplicationWindowExpired(
  attempt: CommandAttempt | null,
  now = Date.now(),
): boolean {
  return attempt !== null && now - attempt.createdAt >= DeduplicationWindowMs
}

/**
 * The attempt the next click uses. `previous` is what the panel remembers, `freshRequestId` is
 * what it generates when a new id is needed.
 */
export function nextAttempt(
  previous: CommandAttempt | null,
  commandId: string,
  params: Record<string, unknown>,
  outcome: CommandAttemptOutcome | null,
  freshRequestId: string,
  now = Date.now(),
): CommandAttempt {
  const key = paramsKey(params)
  const reusable = previous
    && previous.commandId === commandId
    && previous.paramsKey === key
    && isUnresolved(outcome)
    && !isDeduplicationWindowExpired(previous, now)

  if (reusable) return previous

  return { requestId: freshRequestId, commandId, paramsKey: key, createdAt: now }
}

/**
 * A repeat after a definite result is a new action. For a command the manifest does not call
 * idempotent, the UI asks first: restarting a panel or unlocking a door twice is not a retry.
 *
 * An unresolved attempt is repeated silently only while the adapter still remembers it. Once the
 * deduplication window has expired the repeat is a new command too, so it needs the same warning.
 */
export function requiresRepeatConfirmation(
  idempotent: boolean,
  outcome: CommandAttemptOutcome | null,
  expired = false,
): boolean {
  if (idempotent) return false
  const definite = outcome === 'accepted' || outcome === 'rejected'
  return definite || expired
}
