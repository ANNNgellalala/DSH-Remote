// Guard tests for the gateway configuration object.
//
// Why this exists: a key that is *missing* from loadConfig() does not throw at
// startup - it becomes `undefined` at the use site. `setTimeout(fn, undefined)`
// fires on the next tick, so `config.httpTimeoutMs` going missing turned every
// tunneled request into an instant 504 while the service still reported healthy.
// That is a silent, total outage, so every timeout is asserted here by name and
// every `*Ms` key is asserted to be a finite number.
//
// Run: cd vps && npm test
import assert from 'node:assert/strict'
import fs from 'node:fs'
import os from 'node:os'
import path from 'node:path'
import test from 'node:test'

import { loadConfig } from '../config.mjs'

/** Load the config with a controlled environment (TLS off => no cert files needed). */
function load (overrides = {}) {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'dsh-gw-config-'))
  const saved = new Map()
  const env = { TLS_ENABLED: '0', GATEWAY_ROOT: root, ...overrides }
  try {
    for (const [name, value] of Object.entries(env)) {
      saved.set(name, process.env[name])
      if (value === undefined) delete process.env[name]
      else process.env[name] = String(value)
    }
    return loadConfig(root)
  } finally {
    for (const [name, value] of saved) {
      if (value === undefined) delete process.env[name]
      else process.env[name] = value
    }
    fs.rmSync(root, { recursive: true, force: true })
  }
}

test('every timeout key is a finite number (a missing key silently means "fire now")', () => {
  const config = load()
  // Name them explicitly: a new timeout must be added here, and a removed one
  // fails loudly instead of turning into `undefined` at its use site.
  const required = [
    'tunnelSilenceTimeoutMs',
    'offlineTtlMs',
    'httpTimeoutMs',
    'requestTimeoutMs',
    'wsOpenTimeoutMs',
    'phonePingIntervalMs',
    'phonePongTimeoutMs'
  ]
  for (const key of required) {
    assert.ok(key in config, `config is missing ${key}`)
    const value = config[key]
    assert.equal(typeof value, 'number', `${key} must be a number, got ${typeof value}`)
    assert.ok(Number.isFinite(value), `${key} must be finite, got ${value}`)
    // 0 is a legitimate "disable" value only for the opt-out knob.
    const nullable = key === 'phonePingIntervalMs'
    assert.ok(nullable ? value >= 0 : value > 0, `${key} must be ${nullable ? '>= 0' : '> 0'}, got ${value}`)
  }

  // Any other `*Ms` key that appears later must still be a real number.
  for (const key of Object.keys(config).filter((name) => name.endsWith('Ms'))) {
    assert.ok(Number.isFinite(config[key]), `${key} must be finite, got ${config[key]}`)
  }
})

test('the HTTP stream timeout keeps its historical default', () => {
  // Regression: inserting requestTimeoutMs silently dropped httpTimeoutMs, and
  // every /connect through the tunnel answered 504 in ~2 ms.
  const config = load()
  assert.equal(config.httpTimeoutMs, 120_000)
})

test('the whole-request budget is long enough for a slow large upload', () => {
  const config = load()
  // 200 MiB at a pessimistic 20 KB/s is ~10000 s; the shipped default must at
  // least cover the 35 MiB APK on a 0.4 Mbit/s uplink (~12 min).
  assert.ok(config.requestTimeoutMs >= 900_000, `requestTimeoutMs too small: ${config.requestTimeoutMs}`)
  assert.ok(config.requestTimeoutMs > config.httpTimeoutMs, 'the request budget must exceed one stream timeout')
})

test('timeout values are overridable from the environment', () => {
  const config = load({ HTTP_TIMEOUT_MS: '45000', REQUEST_TIMEOUT_MS: '2500' })
  assert.equal(config.httpTimeoutMs, 45_000)
  assert.equal(config.requestTimeoutMs, 2500)
})

test('an invalid timeout is rejected instead of silently becoming NaN', () => {
  assert.throws(() => load({ HTTP_TIMEOUT_MS: 'soon' }), /HTTP_TIMEOUT_MS/)
})

test('flow-control watermarks are ordered pause > resume', () => {
  const config = load()
  assert.ok(config.phoneBufferPauseBytes > config.phoneBufferResumeBytes)
  assert.ok(config.phoneBufferHardCapBytes >= config.phoneBufferPauseBytes)
})
