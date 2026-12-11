/**
 * When a repeated command keeps its request_id. The adapter deduplicates by (device_id,
 * request_id), so the id must survive exactly the attempts whose outcome is unknown — a transport
 * error, a timeout, or a 503 — and must change once the attempt has a definite answer. Changing the
 * command or its parameters is a different request and gets a new id.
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
}

/** A stable key for a flat parameter object, independent of key order. */
export function paramsKey(params: Record<string, unknown>): string {
  return JSON.stringify(
    Object.keys(params).sort().map((key) => [key, params[key]]),
  )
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
): CommandAttempt {
  const key = paramsKey(params)
  const unresolved = outcome === null
    || outcome === 'timeout'
    || outcome === 'transport'
    || outcome === 'error'

  if (previous
      && previous.commandId === commandId
      && previous.paramsKey === key
      && unresolved) {
    return previous
  }

  return { requestId: freshRequestId, commandId, paramsKey: key }
}

/**
 * A repeat after a definite result is a new action. For a command the manifest does not call
 * idempotent, the UI asks first: restarting a panel or unlocking a door twice is not a retry.
 */
export function requiresRepeatConfirmation(
  idempotent: boolean,
  outcome: CommandAttemptOutcome | null,
): boolean {
  const definite = outcome === 'accepted' || outcome === 'rejected'
  return definite && !idempotent
}
