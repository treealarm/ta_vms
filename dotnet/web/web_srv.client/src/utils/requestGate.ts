/**
 * Latest-answer-wins gate for reads whose answers can arrive out of order: a poll that fired
 * twice, a refresh racing the read it interrupted, an answer for the object the screen has
 * already left. Every request begins a token; only the token of the most recent request, on an
 * open gate, may touch state.
 *
 * A token is meaningful only against the gate that issued it, so a caller captures its gate when
 * it starts the request and checks the answer against that same gate — never against whatever
 * gate the component holds by then.
 */
export type RequestGate = {
  /** Starts a request: older tokens stop being current, and this one starts being current. */
  begin: () => number
  /** Whether the token still belongs to the most recent request and the gate is still open. */
  isCurrent: (token: number) => boolean
  /** Closes the gate for good: no token is current afterwards, so no answer lands after this. */
  close: () => void
}

export function createRequestGate(): RequestGate {
  let latest = 0
  let open = true

  return {
    begin: () => {
      latest += 1
      return latest
    },
    isCurrent: (token) => open && token === latest,
    close: () => {
      open = false
    },
  }
}
