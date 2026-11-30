// Wire tests for the connector side of the tunnel codec.
//
// The connector ships as a standalone bundle, so it carries its own copy of the
// frame builders (`relay/src/tunnel-codec.mjs`). These assertions must match
// `vps/test/tunnel-codec.test.mjs`: same bytes out, same bytes back.
//
// Run: cd relay && npm test
import assert from 'node:assert/strict'
import test from 'node:test'

import {
  TUNNEL_FRAME,
  WS_MSG_GZ_MIN_BYTES,
  buildHello,
  buildWsMsg,
  packWsPayload,
  unpackWsPayload
} from '../src/tunnel-codec.mjs'

const sessionEvent = (count = 40) => Buffer.from(JSON.stringify({
  type: 'item',
  streamId: '7',
  value: {
    type: 'event',
    records: Array.from({ length: count }, (_, index) => ({
      seq: index,
      type: 'assistant/message',
      text: '会话内容 payload that deflates well because it repeats 会话内容'
    }))
  }
}), 'utf8')

test('buildWsMsg produces the gateway-compatible shape', () => {
  assert.deepEqual(buildWsMsg({ id: 's1', op: 2, b64: 'QUJD', gz: true }), {
    id: 's1',
    kind: TUNNEL_FRAME.WS_MSG,
    op: 2,
    b64: 'QUJD',
    gz: true
  })
  assert.deepEqual(buildWsMsg({ id: 's1', op: 1, b64: 'QUJD' }), {
    id: 's1',
    kind: TUNNEL_FRAME.WS_MSG,
    op: 1,
    b64: 'QUJD'
  })
})

test('hello mirrors the gateway builder', () => {
  assert.deepEqual(buildHello({ version: '0.7.2', caps: ['backpressure', 'gz'] }), {
    kind: TUNNEL_FRAME.HELLO,
    version: '0.7.2',
    caps: ['backpressure', 'gz']
  })
})

test('large frames are deflated and round-trip byte-for-byte', () => {
  const payload = sessionEvent()
  assert.ok(payload.length >= WS_MSG_GZ_MIN_BYTES)
  const packed = packWsPayload(payload)
  assert.equal(packed.gz, true)
  assert.ok(packed.storedBytes < payload.length, 'deflate must not be bigger than base64')
  assert.deepEqual(unpackWsPayload({ b64: packed.b64, gz: packed.gz }), payload)
})

test('frames under the threshold stay plain (no wasted zlib work)', () => {
  const tiny = Buffer.from('{"args":{"text":"hi"}}')
  const packed = packWsPayload(tiny)
  assert.equal(packed.gz, false)
  assert.deepEqual(unpackWsPayload(packed), tiny)
})

test('the kill switch forces the plain form', () => {
  const packed = packWsPayload(sessionEvent(), { enabled: false })
  assert.equal(packed.gz, false)
})

test('a binary payload survives the round-trip', () => {
  const binary = Buffer.from(Array.from({ length: 4096 }, (_, i) => i % 256))
  const packed = packWsPayload(binary)
  assert.deepEqual(unpackWsPayload(packed), binary)
})
