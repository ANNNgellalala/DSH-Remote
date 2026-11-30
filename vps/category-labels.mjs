// Operator-editable display labels for the resource-centre categories.
//
// The *structural* truth for a category (id, flavor, directory, retention,
// upload validation) lives in resources.mjs and must not change without a
// redeploy. Only the two human-facing strings - `title` and `description` - are
// read from CATEGORY_LABELS_FILE (default /etc/dsh-remote/categories.json), so
// rewording the download page no longer needs an edit + restart of the gateway.
//
// Contract:
//   * missing file          -> built-in defaults (silent)
//   * unreadable/invalid    -> keep the last successfully parsed labels, fall
//                              back to defaults on the first read
//   * bad entry (unknown id, empty/over-long text, control chars) -> that entry
//                              is ignored, the rest still applies
//   * every failure path logs at most once per distinct error message, so a
//                              broken file cannot spam the journal per request
//
// The file is re-parsed when its mtime or size changes, i.e. edits take effect
// on the next request without restarting the process. Write it atomically
// (tmp file + rename) so a reader never sees a half-written document.
import fs from 'node:fs'

export const DEFAULT_LABELS_FILE = '/etc/dsh-remote/categories.json'

/** Defensive cap; the real document is a few hundred bytes. */
const MAX_FILE_BYTES = 64 * 1024
const MAX_TITLE_LENGTH = 60
const MAX_DESCRIPTION_LENGTH = 300
// eslint-disable-next-line no-control-regex
const CONTROL_CHARS = /[\u0000-\u001f\u007f]/

/** id -> { mtimeMs, size, labels, lastError } */
const states = new Map()

const EMPTY_LABELS = new Map()

function normalizeText (value, maxLength) {
  if (typeof value !== 'string') return null
  const text = value.trim()
  if (text.length === 0 || text.length > maxLength) return null
  if (CONTROL_CHARS.test(text)) return null
  return text
}

/** Log at most once per distinct message per file (keeps the journal clean). */
function warnOnce (filePath, message, log) {
  const state = states.get(filePath) ?? { mtimeMs: -1, size: -1, labels: EMPTY_LABELS }
  if (state.lastError === message) return
  state.lastError = message
  states.set(filePath, state)
  log(`[category-labels] ${filePath}: ${message}`)
}

/**
 * Parse the labels document.
 * Accepts either `{ categories: { <id>: { title, description } } }` or the bare
 * `{ <id>: { title, description } }` map. Throws on structural problems so the
 * caller can keep the previous good version.
 *
 * @param {string} rawText
 * @param {string[]} knownIds category ids that exist in code
 * @param {(message: string) => void} [log] receives per-entry warnings
 * @returns {Map<string, {title?: string, description?: string}>}
 */
export function parseCategoryLabels (rawText, knownIds = [], log = () => {}) {
  let doc
  try {
    doc = JSON.parse(rawText)
  } catch (error) {
    throw new Error(`invalid JSON: ${error?.message ?? error}`)
  }

  if (!doc || typeof doc !== 'object' || Array.isArray(doc)) {
    throw new Error('expected a JSON object')
  }

  const table = doc.categories && typeof doc.categories === 'object' && !Array.isArray(doc.categories)
    ? doc.categories
    : doc

  const known = new Set(knownIds)
  const labels = new Map()

  for (const [id, patch] of Object.entries(table)) {
    if (id === 'version') continue
    if (!known.has(id)) {
      log(`unknown category id ${JSON.stringify(id)} ignored (known: ${knownIds.join(', ')})`)
      continue
    }
    if (!patch || typeof patch !== 'object' || Array.isArray(patch)) {
      log(`category ${id}: expected an object, ignored`)
      continue
    }

    const title = normalizeText(patch.title, MAX_TITLE_LENGTH)
    const description = normalizeText(patch.description, MAX_DESCRIPTION_LENGTH)
    if (patch.title !== undefined && title === null) {
      log(`category ${id}: title ignored (empty, over ${MAX_TITLE_LENGTH} chars or contains control characters)`)
    }
    if (patch.description !== undefined && description === null) {
      log(`category ${id}: description ignored (empty, over ${MAX_DESCRIPTION_LENGTH} chars or contains control characters)`)
    }

    if (title === null && description === null) continue
    labels.set(id, {
      ...(title === null ? {} : { title }),
      ...(description === null ? {} : { description })
    })
  }

  return labels
}

/**
 * Current labels for `filePath`, re-parsed only when the file changed.
 * Never throws: any failure falls back to the last good labels (or defaults).
 *
 * @param {string} [filePath]
 * @param {{ knownIds?: string[], log?: (message: string) => void }} [options]
 * @returns {Map<string, {title?: string, description?: string}>}
 */
export function currentCategoryLabels (filePath = DEFAULT_LABELS_FILE, { knownIds = [], log = defaultLog } = {}) {
  if (!filePath) return EMPTY_LABELS

  let stat
  try {
    stat = fs.statSync(filePath)
  } catch (error) {
    if (error?.code === 'ENOENT') {
      // No override file: built-in defaults, no noise in the journal.
      states.delete(filePath)
      return EMPTY_LABELS
    }
    warnOnce(filePath, `cannot stat file (${error?.code ?? error?.message ?? error}); using previous labels`, log)
    return states.get(filePath)?.labels ?? EMPTY_LABELS
  }

  if (!stat.isFile()) {
    warnOnce(filePath, 'not a regular file; using previous labels', log)
    return states.get(filePath)?.labels ?? EMPTY_LABELS
  }

  const cached = states.get(filePath)
  if (cached && cached.mtimeMs === stat.mtimeMs && cached.size === stat.size) {
    return cached.labels
  }

  if (stat.size > MAX_FILE_BYTES) {
    warnOnce(filePath, `file is ${stat.size} bytes (limit ${MAX_FILE_BYTES}); using previous labels`, log)
    return cached?.labels ?? EMPTY_LABELS
  }

  let labels
  try {
    labels = parseCategoryLabels(fs.readFileSync(filePath, 'utf8'), knownIds, (message) => warnOnce(filePath, message, log))
  } catch (error) {
    warnOnce(filePath, `${error?.message ?? error}; using previous labels`, log)
    return cached?.labels ?? EMPTY_LABELS
  }

  states.set(filePath, { mtimeMs: stat.mtimeMs, size: stat.size, labels, lastError: undefined })
  return labels
}

/**
 * Merge overrides onto a category definition. Returns the original object when
 * there is nothing to override (so callers can rely on referential equality).
 */
export function applyCategoryLabels (category, labels) {
  const patch = labels?.get?.(category?.id)
  if (!patch) return category
  return {
    ...category,
    title: patch.title ?? category.title,
    description: patch.description ?? category.description
  }
}

/** Test helper: forget every cached file state. */
export function resetCategoryLabelsCache () {
  states.clear()
}

function defaultLog (message) {
  // systemd captures stdout/stderr into the journal.
  console.warn(message)
}
