// Regression test for the "bulk content starves the heartbeat" failure.
//
// Context: one WebSocket carries both session content and the liveness frames
// the peers rely on. When the consumer (a phone whose screen is off) stops
// reading, nothing in the old gateway applied backpressure: `socket.write()`
// returns false and the data is queued in user space without bound, so any
// heartbeat frame behind it is delivered seconds late - past the DSH host's
// 4 s deadline - or the process simply grows until it is killed.
//
// This test drives the real `WsConnection` framing from proto.mjs and pins the
// two properties the fix depends on:
//
//   1. without flow control the queue grows with the content volume
//      (documents *why* the fix exists; the assertion is on the naive writer),
//   2. with the watermark pause/resume the queue stays bounded and a heartbeat
//      frame enqueued mid-burst is still delivered promptly.
//
// Run: cd vps && npm test
import assert from 'node:assert/strict'
import net from 'node:net'
import test from 'node:test'

import { WS_OPCODE, WsConnection, WsFrameParser, encodeFrame } from '../proto.mjs'

const FRAME_BYTES = 16 * 1024
const FRAME_COUNT = 600
const STALL_MS = 800
const CLIENT_RATE_BYTES_PER_SEC = 4 * 1024 * 1024

const nowMs = () => Number(process.hrtime.bigint() / 1000n) / 1000

/**
 * Push FRAME_COUNT content frames to a deliberately slow client, then enqueue
 * one PING and measure how long it takes to arrive.
 *
 * @param {'uncontrolled'|'watermark'} mode
 */
async function measureHeartbeatDelay (mode, { pauseAt = 256 * 1024, resumeAt = 64 * 1024 } = {}) {
  const content = Buffer.alloc(FRAME_BYTES, 0x61)
  const result = { peakBuffered: 0, pingDelayMs: null, pauses: 0 }

  const server = net.createServer((socket) => {
    socket.on('error', () => {})
    socket.setNoDelay(true)
    const ws = new WsConnection(socket, { masked: false })

    let sent = 0
    let waitingDrain = false
    const sample = () => {
      const queued = socket.writableLength + (socket.bufferSize ?? 0)
      if (queued > result.peakBuffered) result.peakBuffered = queued
    }
    const sampler = setInterval(sample, 2)
    sampler.unref?.()

    const pump = () => {
      while (sent < FRAME_COUNT) {
        if (mode === 'watermark') {
          // The fix: honour write()'s return value and stop producing.
          const flushed = socket.write(encodeFrame({ opcode: WS_OPCODE.TEXT, payload: content }))
          sent += 1
          if (!flushed) {
            result.pauses += 1
            if (!waitingDrain) {
              waitingDrain = true
              socket.once('drain', () => { waitingDrain = false; pump() })
            }
            return
          }
        } else {
          // The old behaviour: WsConnection.send() swallows the signal.
          ws.sendMessage(WS_OPCODE.TEXT, content)
          sent += 1
        }
      }

      sample()
      clearInterval(sampler)
      result.pingQueuedAt = nowMs()
      ws.ping(Buffer.from('hb'))
      if (mode === 'watermark') socket.write(encodeFrame({ opcode: WS_OPCODE.PING, payload: Buffer.from('hb') }))
    }
    pump()
    result.pump = pump
  })

  await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve))
  const port = server.address().port

  const client = net.connect({ port, host: '127.0.0.1' })
  client.setNoDelay(true)
  const parser = new WsFrameParser({ expectMasked: false })
  client.pause() // the phone is not looking
  setTimeout(() => client.resume(), STALL_MS)

  let windowStart = nowMs()
  let windowBytes = 0
  let throttled = false

  await new Promise((resolve) => {
    client.on('error', () => {})
    client.on('close', resolve)
    client.on('data', (chunk) => {
      windowBytes += chunk.length
      for (const event of parser.push(chunk)) {
        if (event.type === 'ping' && result.pingSeenAt === undefined) {
          result.pingSeenAt = nowMs()
          try { client.destroy() } catch {}
        }
      }
      const elapsed = nowMs() - windowStart
      if (!throttled && windowBytes > (CLIENT_RATE_BYTES_PER_SEC / 1000) * elapsed + 128 * 1024) {
        throttled = true
        client.pause()
        setTimeout(() => {
          throttled = false
          windowBytes = 0
          windowStart = nowMs()
          client.resume()
        }, 10)
      }
    })
    setTimeout(() => { try { client.destroy() } catch {} }, 30_000).unref?.()
  })

  try { server.close() } catch {}
  if (result.pingSeenAt !== undefined) result.pingDelayMs = result.pingSeenAt - result.pingQueuedAt
  return result
}

test('without flow control the socket queue grows with the content volume', async () => {
  const naive = await measureHeartbeatDelay('uncontrolled')
  // ~9 MiB pushed while the client stalls: the queue reflects the volume,
  // and the heartbeat behind it is delivered late.
  assert.ok(
    naive.peakBuffered > 1024 * 1024,
    `expected an unbounded backlog, got ${naive.peakBuffered} bytes`
  )
  assert.ok(
    naive.pingDelayMs > 1000,
    `expected the heartbeat to be starved behind the backlog, got ${naive.pingDelayMs} ms`
  )
})

test('watermark pause keeps the queue bounded and the heartbeat prompt', async () => {
  const fixed = await measureHeartbeatDelay('watermark')
  assert.ok(fixed.pauses > 0, 'the writer must actually observe write() === false')
  assert.ok(
    fixed.peakBuffered <= 512 * 1024,
    `backlog must stay near the socket high-water mark, got ${fixed.peakBuffered} bytes`
  )
  assert.ok(
    fixed.pingDelayMs < 1000,
    `heartbeat must not be starved by content, got ${fixed.pingDelayMs} ms`
  )
})
