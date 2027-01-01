import { Box } from '@mui/material';
import React, { useEffect, useRef, useState } from 'react';
import BboxOverlay from './BboxOverlay'
import EventOverlay from './EventOverlay';
import LiveVideoStatusOverlay, { type LiveVideoStatus } from './LiveVideoStatus'
import { iceServersFromStunUrl } from '../utils/iceServers';
import type { DrawableBox } from './bbox/bboxDraw'

interface CameraStreamProps {
  whepUrl: string;
  /** Camera to pull analytics bboxes for; only used when bboxEnabled. */
  cameraId?: string;
  /** When true, overlays live analytics bboxes on the video (opt-in per card). */
  bboxEnabled?: boolean;
  /** STUN URL from the camera's media router (effectiveWebrtcStunUrl): undefined = public
   *  default, empty string = no STUN (LAN only). */
  stunUrl?: string | null;
  /** Fired once real frames start arriving — the element's clock advancing, which is the only
   *  proof there is (see the note on the watchdog below). Used by SeamlessCameraStream to know
   *  when a stream warming up out of sight is ready to be shown. */
  onFirstFrames?: () => void;
  onFindSimilar?: (box: DrawableBox) => void;
  /** Point automatic tracking at a clicked object; absent where the camera cannot be driven. */
  onTrackObject?: (box: DrawableBox) => void;
  /** The click aims other cameras rather than this one, so the menu item says so. */
  trackAimsOthers?: boolean;
  /** The object automatic tracking is currently following. */
  trackingHighlight?: { source: string; trackId: number; kind: string } | null;
  /** An extra layer over the picture, given the <video> so it can do the letterbox arithmetic.
   *  How the master/slave survey draws and picks its marked spots. */
  overlay?: (videoRef: React.RefObject<HTMLVideoElement | null>) => React.ReactNode;
  /** Native browser controls on the picture. Off by default: a wall cell has controls of its own,
   *  and the native bar both covers the bottom of the tile and swallows clicks meant for it. The
   *  diagnostic live page has nothing around the picture, so it asks for them. */
  controls?: boolean;
}

// A WHEP exchange can succeed in full — session created, peer connection reporting `connected` —
// and still deliver no media. Nothing in the RTCPeerConnection API reports that, so the only proof
// that frames are arriving is the element's own clock. These bound how long a silent cell is left
// alone before it is torn down and re-negotiated.
// Bounds how long one offer may occupy a connection. A browser allows six per origin, and a WHEP
// offer for a path MediaMTX has not brought up yet used to sit there for twelve seconds — long
// enough, with two of them, to starve everything else on the page including the token refresh,
// which then failed and took the whole session down. The gateway now gives up on MediaMTX after
// six seconds and answers 503 (see WhepProxyService.MediaMtxOfferTimeout); this is the backstop
// for the gateway itself going quiet, with room for the push it kicks off first (up to two
// seconds, WhepController.EnsureTimeout) — shorter, and it would cut off the gateway's own answer.
const WHEP_OFFER_TIMEOUT_MS = 10000;
// Deliberately a fixed, short interval rather than a growing one. The usual reason an offer fails
// is that the stream is still being brought up on demand — the gateway says 503 for exactly that —
// and it becomes available within seconds, so this is the moment to keep asking. Backing off here
// was tried and measured: a cell toggled between live and archive never got a retry inside its own
// live window again, and stayed black.
const RETRY_MS = 2000;
const PROGRESS_CHECK_MS = 3000;
const PROGRESS_STALL_LIMIT = 5;
// A stream brought up on demand takes a few seconds; after this long of "not published yet" the
// operator is told the source is not sending video instead of watching "starting" forever.
const STREAM_START_GRACE_MS = 8000;
// The Node lease lives 55 s and is renewed every 30 s after a fresh Site rights check. A lease
// that stops renewing is closed at its source no later than 60 s after the last check.
const SESSION_RENEW_MS = 30000;

class WhepHttpError extends Error {
  readonly status: number;
  constructor(status: number) {
    super(`WHEP failed: ${status}`);
    this.status = status;
  }
}

function statusForWhepHttp(status: number): LiveVideoStatus {
  if (status === 503) return 'streamStarting';
  if (status === 502) return 'serverUnavailable';
  if (status === 404) return 'noServer';
  if (status === 403 || status === 401) return 'forbidden';
  return 'connectionError';
}

const CameraStream: React.FC<CameraStreamProps> = ({
  whepUrl,
  cameraId,
  bboxEnabled = false,
  stunUrl,
  onFirstFrames,
  onFindSimilar,
  onTrackObject,
  trackAimsOthers,
  trackingHighlight,
  overlay,
  controls = false,
}) => {
  const videoRef = useRef<HTMLVideoElement>(null);
  // Announced once per mount. A re-negotiation after a stall is not a new arrival for the caller:
  // it is the same stream still being shown.
  const firstFramesSeenRef = useRef(false);
  const [status, setStatus] = useState<LiveVideoStatus>('connecting');
  const markStreamingRef = useRef<(() => void) | null>(null);
  const pcRef = useRef<RTCPeerConnection | null>(null);
  const retryTimeoutRef = useRef<number | null>(null);
  const progressTimerRef = useRef<number | null>(null);

  useEffect(() => {
    if (!whepUrl) {
      console.error('whepUrl is null');
      setStatus('noStream');
      return;
    }

    let stopped = false;
    let sessionId = 0;
    let reconnecting = false;
    let startTimer: number | null = null;
    let renewTimer: number | null = null;
    let streamStartTimedOut = false;
    const reportStatus = (next: LiveVideoStatus) => {
      if (!stopped) setStatus((prev) => (prev === next ? prev : next));
    };
    const clearStartTimer = () => {
      if (startTimer !== null) {
        window.clearTimeout(startTimer);
        startTimer = null;
      }
    };
    const markStreamStarting = () => {
      if (streamStartTimedOut) return;
      reportStatus('streamStarting');
      if (startTimer === null) {
        startTimer = window.setTimeout(() => {
          startTimer = null;
          if (stopped) return;
          streamStartTimedOut = true;
          reportStatus('noSignal');
        }, STREAM_START_GRACE_MS);
      }
    };
    const markStreaming = () => {
      clearStartTimer();
      streamStartTimedOut = false;
      reportStatus('streaming');
    };
    markStreamingRef.current = markStreaming;
    reportStatus('connecting');
    // Scoped to this effect run, not a ref: when the effect re-runs (whepUrl/stunUrl change), the
    // old run's cleanup must only ever DELETE the session it opened itself, never the new one's.
    let sessionUrl: string | null = null;

    const stopRenew = () => {
      if (renewTimer !== null) {
        window.clearInterval(renewTimer);
        renewTimer = null;
      }
    };

    const closeSession = () => {
      stopRenew();
      if (!sessionUrl) {
        return;
      }
      const url = sessionUrl;
      sessionUrl = null;
      fetch(url, { method: 'DELETE' }).catch(() => {
        // The request failed; the owner-side lease expiry still closes the session.
      });
    };

    const stopWatchdog = () => {
      if (progressTimerRef.current !== null) {
        clearInterval(progressTimerRef.current);
        progressTimerRef.current = null;
      }
    };

    const cleanupAndRetry = (pc?: RTCPeerConnection) => {
      if (stopped || reconnecting) {
        return;
      }

      reconnecting = true;

      console.warn('WebRTC disconnected, retrying...');

      stopWatchdog();
      closeSession();

      if (pc) {
        pc.onconnectionstatechange = null;
        pc.ontrack = null;
        pc.close();
      }

      if (pcRef.current) {
        pcRef.current.onconnectionstatechange = null;
        pcRef.current.ontrack = null;
        pcRef.current.close();
        pcRef.current = null;
      }

      if (retryTimeoutRef.current) {
        clearTimeout(retryTimeoutRef.current);
      }

      retryTimeoutRef.current = window.setTimeout(() => {
        if (stopped) {
          return;
        }

        reconnecting = false;
        startConnection();
      }, RETRY_MS);
    };

    // Watches the one thing that proves media is arriving. Covers both a connection that never
    // completes and one that reports `connected` while MediaMTX streams to nobody — the state a
    // torn-down and re-created cell leaves behind, where the old session is still being fed and
    // the visible element has nothing attached to it.
    const startWatchdog = (pc: RTCPeerConnection) => {
      stopWatchdog();
      let lastTime = -1;
      let stalledChecks = 0;

      progressTimerRef.current = window.setInterval(() => {
        if (stopped || reconnecting) {
          return;
        }

        const el = videoRef.current;
        if (!el) {
          return;
        }

        // A paused element is not a stalled stream: re-negotiating for that would silently undo
        // the pause on every cycle, because a fresh session autoplays. The operator cannot pause a
        // live cell (it has no native controls), but the browser can — a backgrounded tab, an
        // autoplay policy. HAVE_NOTHING is excluded from the exemption on purpose — a connection
        // that never delivered a frame also leaves the element paused, and that is precisely the
        // state this exists to catch.
        if (el.paused && el.readyState > HTMLMediaElement.HAVE_NOTHING) {
          lastTime = el.currentTime;
          stalledChecks = 0;
          return;
        }

        const now = el.currentTime;
        if (now > lastTime) {
          lastTime = now;
          stalledChecks = 0;
          return;
        }

        stalledChecks += 1;
        if (stalledChecks >= PROGRESS_STALL_LIMIT) {
          console.warn('WebRTC delivered no frames, re-negotiating');
          reportStatus('noSignal');
          cleanupAndRetry(pc);
        }
      }, PROGRESS_CHECK_MS);
    };

    const isSessionExpired = (
      currentSession: number,
      pc: RTCPeerConnection
    ) => {
      if (stopped || currentSession !== sessionId) {
        stopWatchdog();
        pc.onconnectionstatechange = null;
        pc.ontrack = null;
        pc.close();
        // A WHEP session may have just been opened (sessionUrl set right before this check)
        // for a connection attempt that's now stale — close it instead of leaking it on MediaMTX.
        closeSession();
        return true;
      }

      return false;
    };

    // This is a non-trickle WHEP exchange (single offer/answer, no PATCH for late-arriving
    // candidates), so any candidate gathered after the offer is sent is lost. Wait for gathering
    // to finish first — capped, so an unreachable STUN server can't stall the connection, since
    // host candidates (enough for same-LAN viewing) are normally ready almost immediately.
    const waitForIceGathering = (pc: RTCPeerConnection, timeoutMs: number) =>
      new Promise<void>((resolve) => {
        if (pc.iceGatheringState === 'complete') {
          resolve();
          return;
        }

        const onChange = () => {
          if (pc.iceGatheringState === 'complete') {
            clearTimeout(timer);
            pc.removeEventListener('icegatheringstatechange', onChange);
            resolve();
          }
        };

        const timer = window.setTimeout(() => {
          pc.removeEventListener('icegatheringstatechange', onChange);
          resolve();
        }, timeoutMs);

        pc.addEventListener('icegatheringstatechange', onChange);
      });

    const startConnection = async () => {
      if (stopped) {
        return;
      }

      const currentSession = ++sessionId;

      if (pcRef.current) {
        pcRef.current.onconnectionstatechange = null;
        pcRef.current.ontrack = null;
        pcRef.current.close();
        pcRef.current = null;
      }

      let pc: RTCPeerConnection;
      try {
        pc = new RTCPeerConnection({ iceServers: iceServersFromStunUrl(stunUrl) });
      } catch (err) {
        // A malformed STUN URL in the media router config makes every attempt throw the same way,
        // so retrying would just spin — report it and leave playback stopped instead.
        console.error('Invalid ICE configuration, live playback disabled:', stunUrl, err);
        reportStatus('connectionError');
        return;
      }

      pcRef.current = pc;

      pc.ontrack = (event) => {
        if (videoRef.current && event.streams?.[0]) {
          videoRef.current.srcObject = event.streams[0];
        }
      };

      pc.onconnectionstatechange = () => {
        const state = pc.connectionState;

        console.log('PC state:', state);

        // 'closed' belongs here too: every close this component performs itself nulls this handler
        // first, so reaching it means the connection went away on its own.
        if (state === 'failed' || state === 'disconnected' || state === 'closed') {
          reportStatus('connectionError');
          cleanupAndRetry(pc);
          return;
        }

        // Armed here rather than when signalling finished: MediaMTX brings a path up on demand, so
        // the wait between a completed offer/answer and the first frame legitimately covers the
        // media server starting to publish. Watching that window would tear an attempt down exactly
        // as it was about to succeed.
        if (state === 'connected') {
          startWatchdog(pc);
        }
      };

      try {
        const offer = await pc.createOffer({
          offerToReceiveAudio: true,
          offerToReceiveVideo: true,
        });

        if (isSessionExpired(currentSession, pc)) {
          return;
        }

        await pc.setLocalDescription(offer);

        if (isSessionExpired(currentSession, pc)) {
          return;
        }

        await waitForIceGathering(pc, 1500);

        if (isSessionExpired(currentSession, pc)) {
          return;
        }

        const offerAbort = new AbortController();
        const offerDeadline = window.setTimeout(() => offerAbort.abort(), WHEP_OFFER_TIMEOUT_MS);
        let resp: Response;
        try {
          resp = await fetch(whepUrl, {
            method: 'POST',
            headers: {
              'Content-Type': 'application/sdp',
            },
            body: offer.sdp,
            signal: offerAbort.signal,
          });
        } finally {
          clearTimeout(offerDeadline);
        }

        // Recorded BEFORE the staleness check below, and that order is the whole point: the check
        // tears the attempt down and calls closeSession(), so anything learned after it can no
        // longer be closed. Location must be a same-origin session URL; a cross-origin or missing
        // Location means there is no verified binding, so no SDP is accepted and no DELETE is sent
        // to an unverified address.
        const rawLocation = resp.headers.get('Location');
        if (rawLocation) {
          try {
            const resolved = new URL(rawLocation, window.location.origin);
            if (resolved.origin === window.location.origin) {
              sessionUrl = rawLocation;
            }
          } catch {
            sessionUrl = null;
          }
        }

        if (isSessionExpired(currentSession, pc)) {
          return;
        }

        if (!resp.ok) {
          throw new WhepHttpError(resp.status);
        }
        if (!sessionUrl) {
          throw new WhepHttpError(502);
        }

        clearStartTimer();
        streamStartTimedOut = false;
        reportStatus('connecting');

        const answerSDP = await resp.text();

        if (isSessionExpired(currentSession, pc)) {
          return;
        }

        await pc.setRemoteDescription({
          type: 'answer',
          sdp: answerSDP,
        });

        if (isSessionExpired(currentSession, pc)) {
          return;
        }

        reconnecting = false;
        stopRenew();
        renewTimer = window.setInterval(() => {
          if (stopped || reconnecting || !sessionUrl) {
            return;
          }
          const url = sessionUrl;
          fetch(`${url}/renew`, { method: 'POST' })
            .then((renewResp) => {
              if (renewResp.status === 400 || renewResp.status === 403 || renewResp.status === 404 ||
                  renewResp.status === 409 || renewResp.status === 410) {
                reportStatus(renewResp.status === 403 ? 'forbidden' : 'noStream');
                cleanupAndRetry(pc);
              }
            })
            .catch(() => {
              // Transient renewal failure: the owner lease expires in 60 s if checks keep failing.
            });
        }, SESSION_RENEW_MS);
      } catch (err) {
        console.error('WebRTC connection error:', err);
        if (err instanceof WhepHttpError) {
          const failure = statusForWhepHttp(err.status);
          if (failure === 'streamStarting') markStreamStarting();
          else reportStatus(failure);
        } else {
          reportStatus('connectionError');
        }
        cleanupAndRetry(pc);
      }
    };

    startConnection();

    return () => {
      stopped = true;
      stopWatchdog();
      stopRenew();
      clearStartTimer();
      if (markStreamingRef.current === markStreaming) markStreamingRef.current = null;

      if (retryTimeoutRef.current) {
        clearTimeout(retryTimeoutRef.current);
        retryTimeoutRef.current = null;
      }

      if (pcRef.current) {
        pcRef.current.onconnectionstatechange = null;
        pcRef.current.ontrack = null;
        pcRef.current.close();
        pcRef.current = null;
      }

      closeSession();
    };
  }, [whepUrl, stunUrl]);

  return (
    <Box
      className="vms-video-frame"
      sx={{
        position: 'relative',
        width: '100%',
        height: '100%',
        overflow: 'hidden',
        display: 'flex',
        alignItems: 'center',
        justifyContent: 'center',
      }}
    >
      <video
        ref={videoRef}
        autoPlay
        playsInline
        muted
        controls={controls}
        onTimeUpdate={() => {
          const el = videoRef.current;
          if (!el || el.currentTime <= 0) return;
          markStreamingRef.current?.();
          if (firstFramesSeenRef.current) return;
          firstFramesSeenRef.current = true;
          onFirstFrames?.();
        }}
        style={{
          width: '100%',
          height: '100%',
          objectFit: 'contain',
        }}
      />
      {/* Analytics bbox overlay — a separate SSE channel + <canvas> layer, fully decoupled from the
          WebRTC pipeline above (and it owns the detection hook, so detection updates never re-render
          this component or the <video>), so enabling it never adds latency to the live video. */}
      {bboxEnabled && cameraId && (
        <BboxOverlay
          videoRef={videoRef}
          cameraId={cameraId}
          onFindSimilar={onFindSimilar}
          onTrackObject={onTrackObject}
          trackAimsOthers={trackAimsOthers}
          highlight={trackingHighlight}
        />
      )}
      {/* Same switch, the other half of the picture: cameras whose analytics produces no geometry
          (cell motion, tamper) announce a condition instead, and it shows as text where a box
          would be. */}
      {bboxEnabled && cameraId && <EventOverlay cameraId={cameraId} enabled />}
      {status !== 'streaming' && <LiveVideoStatusOverlay status={status} />}
      {overlay?.(videoRef)}
    </Box>
  );
};

export default CameraStream;