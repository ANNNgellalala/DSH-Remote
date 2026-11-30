// Wire tests for the tunnel flow-control + payload codec (gateway side).
//
// Pins the exact bytes the desktop connector produces (`relay/src/tunnel-codec.mjs`)
// so the two independently packaged definitions cannot drift:
//   * `gz` payloads round-trip byte-for-byte,
//   * small/incompressible payloads stay plain,
//   * a corrupt or over-large inflated payload is rejected instead of silently
//     corrupting the phone's WebSocket stream.
//
// Run: cd vps && npm test
import assert from 'node:assert/strict'
import test from 'node:test'

import {
  TUNNEL_CAPABILITIES,
  TUNNEL_FRAME,
  buildHello,
  buildWsMsg,
  buildWsPause,
  buildWsResume,
  packWsPayload,
  unpackWsPayload
} from '../proto.mjs'

const jsonFrame = (count = 40) => Buffer.from(JSON.stringify({
  type: 'item',
  streamId: '7',
  value: {
    type: 'event',
    records: Array.from({ length: count }, (_, index) => ({
      seq: index,
      type: 'assistant/message',
      text: '这是一段会话内容 with some ascii text to make deflate worth it'
    }))
  }
}), 'utf8')

test('ws-msg frame keeps the plain form and gains gz only when asked', () => {
  const plain = buildWsMsg({ id: 'abc', op: 1, b64: 'AAAA' })
  assert.deepEqual(plain, { id: 'abc', kind: TUNNEL_FRAME.WS_MSG, op: 1, b64: 'AAAA' })

  const packed = buildWsMsg({ id: 'abc', op: 2, b64: 'AAAA', gz: true })
  assert.equal(packed.gz, true)
  assert.equal(packed.op, 2)
  // `op` is normalised to 1 or 2 (anything else means text).
  assert.equal(buildWsMsg({ id: 'x', op: 9, b64: '' }).op, 1)
})

test('packWsPayload deflates large JSON and round-trips exactly', () => {
  const payload = jsonFrame()
  const packed = packWsPayload(payload)
  assert.equal(packed.gz, true, 'a 12 KB JSON frame must be worth deflating')
  assert.ok(packed.storedBytes < payload.length / 2, `expected >2x win, got ${packed.storedBytes}/${payload.length}`)
  assert.deepEqual(unpackWsPayload({ b64: packed.b64, gz: packed.gz }, 1024 * 1024), payload)
})

test('packWsPayload leaves small or incompressible payloads alone', () => {
  const tiny = Buffer.from('{"type":"item"}')
  const smallPacked = packWsPayload(tiny)
  assert.equal(smallPacked.gz, false)
  assert.equal(smallPacked.b64, tiny.toString('base64'))

  const noise = Buffer.from(Array.from({ length: 8192 }, (_, i) => (i * 37 + 11) % 251))
  const noisePacked = packWsPayload(noise)
  // Random-ish bytes must never get *bigger* than the plain base64 form.
  assert.ok(noisePacked.b64.length <= noise.toString('base64').length)
  assert.deepEqual(unpackWsPayload(noisePacked, 64 * 1024), noise)
})

test('packWsPayload honours the kill switch', () => {
  const payload = jsonFrame()
  const packed = packWsPayload(payload, { enabled: false })
  assert.equal(packed.gz, false)
  assert.equal(packed.b64, payload.toString('base64'))
})

test('unpackWsPayload rejects a payload that inflates past the cap', () => {
  const payload = Buffer.alloc(512 * 1024, 0x41)
  const packed = packWsPayload(payload)
  assert.equal(packed.gz, true)
  assert.throws(
    () => unpackWsPayload({ b64: packed.b64, gz: true }, 1024),
    /maxOutputLength|Cannot create a Buffer larger/
  )
})

test('unpackWsPayload rejects corrupt deflate data instead of writing garbage', () => {
  assert.throws(() => unpackWsPayload({ b64: Buffer.from('not-deflate').toString('base64'), gz: true }, 1024))
})

test('pause/resume frames carry the stream id and optional byte count', () => {
  assert.deepEqual(buildWsPause({ id: 's1', buffered: 1234 }), {
    id: 's1',
    kind: TUNNEL_FRAME.WS_PAUSE,
    buffered: 1234
  })
  assert.deepEqual(buildWsPause({ id: 's1' }), { id: 's1', kind: TUNNEL_FRAME.WS_PAUSE })
  assert.deepEqual(buildWsResume({ id: 's1' }), { id: 's1', kind: TUNNEL_FRAME.WS_RESUME })
})

test('hello advertises capabilities and tolerates junk', () => {
  assert.deepEqual(buildHello({ version: '0.7.2', caps: ['backpressure', 'gz'] }), {
    kind: TUNNEL_FRAME.HELLO,
    version: '0.7.2',
    caps: ['backpressure', 'gz']
  })
  assert.deepEqual(buildHello({}), { kind: TUNNEL_FRAME.HELLO, version: '', caps: [] })
  assert.deepEqual(TUNNEL_CAPABILITIES, { BACKPRESSURE: 'backpressure', GZ: 'gz' })
})
