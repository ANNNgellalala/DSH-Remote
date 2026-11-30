// Tunnel payload codec + frame builders used by the gateway connector.
//
// Why this is a local copy instead of an import from `vps/proto.mjs`:
// the relay ships as a standalone DSH bundle (`scripts/package-relay-plugin.ps1`
// stages only `relay/src/*.mjs` + package.json + cordis.patch.yml), so it cannot
// reach outside the package at runtime. The two definitions must stay in sync;
// `relay/test/tunnel-codec.test.mjs` pins the wire shape, and the gateway's
// `vps/test/tunnel-codec.test.mjs` pins the decoding side of the same bytes.
import zlib from 'node:zlib'

/** Kind names exchanged with the gateway inside `GET /__gateway/tunnel`. */
export const TUNNEL_FRAME = Object.freeze({
  HELLO: 'hello',
  WS_MSG: 'ws-msg'
})

/** Smallest payload worth deflating; below it base64 inflation eats the win. */
export const WS_MSG_GZ_MIN_BYTES = 1024

/** Capability advertisement sent right after the tunnel handshake. */
export function buildHello ({ version, caps }) {
  return {
    kind: TUNNEL_FRAME.HELLO,
    version: String(version ?? ''),
    caps: Array.isArray(caps) ? caps.map(String) : []
  }
}

/**
 * A `ws-msg` tunnel frame. `op` is the phone-facing WebSocket opcode (1=text,
 * 2=binary); `gz` marks a deflated `b64` payload.
 */
export function buildWsMsg ({ id, op, b64, gz }) {
  const frame = { id, kind: TUNNEL_FRAME.WS_MSG, op: op === 2 ? 2 : 1, b64: String(b64 ?? '') }
  if (gz === true) frame.gz = true
  return frame
}

/**
 * Pack one upstream WS payload for the tunnel. Returns the plain base64 form
 * when deflate would not make it smaller, when the payload is small, or when
 * the feature is disabled.
 *
 * The phone's WebSocket still receives the original bytes: only the
 * desktop <-> gateway hop shrinks.
 *
 * @param {Buffer} payload
 * @param {{enabled?: boolean, minBytes?: number}} options
 * @returns {{b64: string, gz: boolean, storedBytes: number}}
 */
export function packWsPayload (payload, { enabled = true, minBytes = WS_MSG_GZ_MIN_BYTES } = {}) {
  const plain = payload.toString('base64')
  if (!enabled || payload.length < minBytes) return { b64: plain, gz: false, storedBytes: plain.length }
  try {
    const packed = zlib.deflateRawSync(payload, { level: zlib.constants.Z_BEST_SPEED })
    const b64 = packed.toString('base64')
    if (b64.length < plain.length) return { b64, gz: true, storedBytes: b64.length }
  } catch {
    // Fall through to the always-correct plain form.
  }
  return { b64: plain, gz: false, storedBytes: plain.length }
}

/**
 * Unpack a `ws-msg` payload (mirror of the gateway's decoder).
 * @param {{b64?: string, gz?: boolean}} frame
 * @param {number} maxBytes
 * @returns {Buffer}
 */
export function unpackWsPayload (frame, maxBytes = 16 * 1024 * 1024) {
  const raw = Buffer.from(String(frame?.b64 ?? ''), 'base64')
  if (frame?.gz !== true) return raw
  return zlib.inflateRawSync(raw, { maxOutputLength: Math.max(1, Number(maxBytes) || 16 * 1024 * 1024) })
}
