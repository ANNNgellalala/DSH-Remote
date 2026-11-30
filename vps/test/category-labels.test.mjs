// Unit tests for the operator-editable category labels (node:test, no network).
//
// The point of this module is that rewording the download page never needs a
// code edit or a restart, and that a broken file degrades to the previous good
// labels (or the built-in defaults) instead of taking the page down.
import assert from 'node:assert/strict'
import fs from 'node:fs'
import os from 'node:os'
import path from 'node:path'
import test from 'node:test'

import {
  applyCategoryLabels,
  currentCategoryLabels,
  DEFAULT_LABELS_FILE,
  parseCategoryLabels,
  resetCategoryLabelsCache
} from '../category-labels.mjs'
import { RESOURCE_CATEGORIES, scanCategories } from '../resources.mjs'
import { makeFixture } from './fixtures.mjs'

const KNOWN = RESOURCE_CATEGORIES.map((category) => category.id)

/** A throw-away directory holding one labels file. */
function withLabelsFile (content, fn) {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'dsh-gw-labels-test-'))
  const file = path.join(root, 'categories.json')
  if (content !== undefined) fs.writeFileSync(file, content)
  try {
    return fn(file, root)
  } finally {
    resetCategoryLabelsCache()
    fs.rmSync(root, { recursive: true, force: true })
  }
}

const SMARTBILL_DEFAULT = RESOURCE_CATEGORIES.find((category) => category.id === 'smartbill')

test('parseCategoryLabels accepts the wrapped document form', () => {
  const labels = parseCategoryLabels(JSON.stringify({
    version: 1,
    categories: {
      smartbill: { title: 'SmartBill 客户端', description: '正式签名 APK' }
    }
  }), KNOWN)

  assert.deepEqual(labels.get('smartbill'), { title: 'SmartBill 客户端', description: '正式签名 APK' })
  assert.equal(labels.size, 1)
})

test('parseCategoryLabels accepts the bare id -> patch map', () => {
  const labels = parseCategoryLabels(JSON.stringify({ relay: { description: '插件包' } }), KNOWN)

  assert.deepEqual(labels.get('relay'), { description: '插件包' })
})

test('parseCategoryLabels ignores unknown ids but keeps the rest', () => {
  const warnings = []
  const labels = parseCategoryLabels(JSON.stringify({
    categories: {
      smartbil: { description: '拼错的 id' },
      docs: { description: '文档' }
    }
  }), KNOWN, (message) => warnings.push(message))

  assert.deepEqual([...labels.keys()], ['docs'])
  assert.equal(warnings.length, 1)
  assert.match(warnings[0], /unknown category id "smartbil"/)
})

test('parseCategoryLabels drops invalid fields but keeps the valid sibling', () => {
  const warnings = []
  const labels = parseCategoryLabels(JSON.stringify({
    categories: {
      smartbill: { title: 'x'.repeat(61), description: '正常说明' },
      docs: { title: '   ', description: '文档' }
    }
  }), KNOWN, (message) => warnings.push(message))

  // Over-long title ignored -> only description survives, so the category keeps its default title.
  assert.deepEqual(labels.get('smartbill'), { description: '正常说明' })
  // Blank title ignored for the same reason.
  assert.deepEqual(labels.get('docs'), { description: '文档' })
  assert.equal(warnings.length, 2)
  assert.ok(warnings.every((message) => /ignored/.test(message)))
})

test('parseCategoryLabels rejects control characters and over-long descriptions', () => {
  const labels = parseCategoryLabels(JSON.stringify({
    categories: {
      smartbill: { description: `带\n换行` },
      relay: { description: 'y'.repeat(301) }
    }
  }), KNOWN)

  assert.equal(labels.size, 0)
})

test('parseCategoryLabels throws on malformed documents', () => {
  assert.throws(() => parseCategoryLabels('{ not json', KNOWN), /invalid JSON/)
  assert.throws(() => parseCategoryLabels('[]', KNOWN), /expected a JSON object/)
  assert.throws(() => parseCategoryLabels('"text"', KNOWN), /expected a JSON object/)
  assert.throws(() => parseCategoryLabels('null', KNOWN), /expected a JSON object/)
})

test('currentCategoryLabels returns defaults when the file is absent', () => {
  withLabelsFile(undefined, (file) => {
    const logs = []
    const labels = currentCategoryLabels(file, { knownIds: KNOWN, log: (message) => logs.push(message) })

    assert.equal(labels.size, 0)
    assert.deepEqual(logs, [], 'a missing file is not an error')
  })
})

test('currentCategoryLabels picks up an edit without a restart', () => {
  withLabelsFile(JSON.stringify({ categories: { smartbill: { description: '第一版' } } }), (file) => {
    assert.equal(currentCategoryLabels(file, { knownIds: KNOWN }).get('smartbill').description, '第一版')

    // Same length would not be enough on a coarse-mtime filesystem: bump mtime explicitly.
    fs.writeFileSync(file, JSON.stringify({ categories: { smartbill: { description: '第二版' } } }))
    const future = new Date(Date.now() + 5_000)
    fs.utimesSync(file, future, future)

    assert.equal(currentCategoryLabels(file, { knownIds: KNOWN }).get('smartbill').description, '第二版')
  })
})

test('currentCategoryLabels reuses the cached parse while the file is unchanged', () => {
  withLabelsFile(JSON.stringify({ categories: { docs: { description: '文档' } } }), (file) => {
    const first = currentCategoryLabels(file, { knownIds: KNOWN })
    const second = currentCategoryLabels(file, { knownIds: KNOWN })

    assert.equal(second, first, 'same Map instance while mtime/size are unchanged')
  })
})

test('currentCategoryLabels keeps the last good labels when the file breaks', () => {
  withLabelsFile(JSON.stringify({ categories: { docs: { description: '好的一版' } } }), (file) => {
    assert.equal(currentCategoryLabels(file, { knownIds: KNOWN }).get('docs').description, '好的一版')

    fs.writeFileSync(file, '{ broken')
    const future = new Date(Date.now() + 5_000)
    fs.utimesSync(file, future, future)

    const logs = []
    const labels = currentCategoryLabels(file, { knownIds: KNOWN, log: (message) => logs.push(message) })
    assert.equal(labels.get('docs').description, '好的一版', 'previous good version survives')
    assert.equal(logs.length, 1)
    assert.match(logs[0], /invalid JSON/)
  })
})

test('currentCategoryLabels falls back to defaults when the first read is broken', () => {
  withLabelsFile('{ broken', (file) => {
    const labels = currentCategoryLabels(file, { knownIds: KNOWN, log: () => {} })

    assert.equal(labels.size, 0)
  })
})

test('applyCategoryLabels leaves the definition untouched without an override', () => {
  const labels = new Map()

  assert.equal(applyCategoryLabels(SMARTBILL_DEFAULT, labels), SMARTBILL_DEFAULT)
  assert.equal(applyCategoryLabels(SMARTBILL_DEFAULT, undefined), SMARTBILL_DEFAULT)
})

test('applyCategoryLabels merges only the provided fields', () => {
  const merged = applyCategoryLabels(SMARTBILL_DEFAULT, new Map([['smartbill', { description: '新说明' }]]))

  assert.equal(merged.description, '新说明')
  assert.equal(merged.title, SMARTBILL_DEFAULT.title, 'title keeps the built-in default')
  assert.equal(merged.flavor, SMARTBILL_DEFAULT.flavor, 'structure is never overridden')
  assert.equal(merged.id, SMARTBILL_DEFAULT.id)
})

test('scanCategories applies the override file (download page + JSON index source)', () => {
  const fixture = makeFixture()
  const labelsFile = path.join(fixture.root, 'categories.json')
  fs.writeFileSync(labelsFile, JSON.stringify({
    categories: { smartbill: { title: 'SmartBill（自定义）', description: '自定义说明' } }
  }))

  try {
    const categories = scanCategories({ resourceDir: fixture.resourceDir, categoryLabelsFile: labelsFile })
    const smartbill = categories.find((category) => category.id === 'smartbill')
    const docs = categories.find((category) => category.id === 'docs')

    assert.equal(smartbill.title, 'SmartBill（自定义）')
    assert.equal(smartbill.description, '自定义说明')
    assert.equal(smartbill.id, 'smartbill')
    assert.equal(smartbill.flavor, 'apk', 'flavor still comes from code')
    // Untouched categories keep the built-in strings.
    assert.equal(docs.title, RESOURCE_CATEGORIES.find((category) => category.id === 'docs').title)
  } finally {
    resetCategoryLabelsCache()
    fixture.cleanup()
  }
})

test('DEFAULT_LABELS_FILE points at the documented path', () => {
  assert.equal(DEFAULT_LABELS_FILE, '/etc/dsh-remote/categories.json')
})
