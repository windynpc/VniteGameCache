const path = require('path')
const crypto = require('crypto')
const { isDeepStrictEqual: equal } = require('util')
const { getWrapperProcessName, isWrapperShortcutPathForGame, pathEquals } = require('./routes')
const { normalizeGuid } = require('../per-game-wrapper-migration')

// Explicit ownership boundary. Never replace path, launcher, utils or the whole local document.
const fields = [
  'path.gamePath', 'launcher.mode', 'launcher.fileConfig.path', 'launcher.fileConfig.args',
  'launcher.fileConfig.monitorMode', 'launcher.fileConfig.monitorPath',
  'launcher.scriptConfig.command', 'launcher.scriptConfig.workingDirectory',
  'launcher.scriptConfig.monitorMode', 'launcher.scriptConfig.monitorPath'
]
const pick = doc => fields.map(key => key.split('.').reduce((obj, part) => obj?.[part], doc))
const complete = values => Array.isArray(values) && values.length === fields.length &&
  values.every((value, i) => [3, 6].includes(i) ? Array.isArray(value) : typeof value === 'string')
const digest = value => crypto.createHash('sha256').update(JSON.stringify(value)).digest('hex')

function managed(values, id, wrapper, root, perGame) {
  if (!complete(values) || !wrapper) return false
  const [game, mode, link, args, kind, monitor, command, cwd, scriptKind, scriptMonitor] = values
  const expected = perGame ? wrapper : getWrapperProcessName(wrapper)
  return mode === 'file' && pathEquals(game, link) && isWrapperShortcutPathForGame(link, id) &&
    pathEquals(path.dirname(link), root) && args.length === 0 && command.length === 0 &&
    kind === (perGame ? 'file' : 'process') && scriptKind === kind &&
    pathEquals(monitor, expected) && pathEquals(scriptMonitor, expected) && pathEquals(cwd, path.dirname(wrapper))
}

function classify({ id, local, baseline, migration, wrapper, root, journal, processState }) {
  const current = pick(local)
  const row = state => ({ id, state })
  if (processState === 'running') return row('Running')
  if (processState !== 'stopped' || !local || (local._id && local._id !== id)) return row('Conflict')
  if (journal && ['Restoring', 'Detached'].includes(journal.state)) {
    const { before, after } = journal
    if (!complete(before) || !complete(after) || journal.id !== id ||
        !equal(after, pick(baseline?.local_doc)) || baseline?.game_id !== id ||
        !managed(before, id, migration?.per_game_wrapper_exe || wrapper, root, !!migration) ||
        !['restore', 'undo'].includes(journal.direction)) return row('Conflict')
    if (journal.state === 'Detached' && !equal(current, after)) return row('Conflict')
    if (!current.every((v, i) => equal(v, before[i]) || equal(v, after[i]))) return row('Conflict')
    return { id, state: journal.state, before, after, direction: journal.direction, current }
  }
  const original = baseline?.local_doc
  const target = pick(original)
  if (!original || !complete(target) || target[1] !== 'file' || !target[2].trim()) return row('MissingBaseline')
  if (baseline.game_id !== id || (original._id && original._id !== id) ||
      !path.isAbsolute(target[2]) || !pathEquals(target[0], target[2]) ||
      isWrapperShortcutPathForGame(target[2], id) || pathEquals(target[2], wrapper) ||
      pathEquals(target[2], migration?.per_game_wrapper_exe) || !complete(current)) return row('Conflict')
  if (equal(current, target)) return row('Detached')
  if (migration) {
    // The intermediate snapshot proves ownership only. The target is always the first pre-VGC document.
    if (migration.state !== 'migrated' || migration.game_id !== id ||
        !pathEquals(migration.migrated_shortcut_path, current[2]) ||
        !managed(pick(migration.local_doc), id, wrapper, root, false) ||
        !managed(current, id, migration.per_game_wrapper_exe, root, true)) return row('Conflict')
  } else if (!managed(current, id, wrapper, root, false)) return row('Conflict')
  return { id, state: 'Managed', before: current, after: target, current }
}

async function inspect(api, id, probe) {
  const get = key => api.PluginDB.getValue(key, null)
  const migration = await get('perGameWrapperBackup:' + id)
  const processState = await probe(id, migration?.per_game_wrapper_exe || '')
  const local = await api.GameDB.getGameLocal(id)
  return classify({
    id, local, processState, migration, baseline: await get('launchBackup:' + id),
    journal: await get('restoreJournal:' + id),
    wrapper: await get('wrapperLauncherPath') || process.env.VGC_WRAPPER_PATH,
    root: await get('launcherShortcutRoot') || path.join(require('./paths').getLocalAppDataRoot(), 'launchers')
  })
}

async function persist(db, key, value) {
  await db.setValue(key, value)
  if (!equal(await db.getValue(key, null), value)) throw Error('snapshot verification failed')
}

async function change(api, row, direction) {
  const { id, before, after } = row
  const key = 'restoreJournal:' + id
  const snapshot = { id, before, after, direction, state: 'Restoring' }
  await persist(api.PluginDB, key, snapshot)
  const target = direction === 'undo' ? before : after
  const expected = [...row.current]
  for (let i = 0; i < fields.length; i++) {
    if (equal(expected[i], target[i])) continue
    const fresh = pick(await api.GameDB.getGameLocal(id))
    if (!equal(fresh, expected)) return 'Conflict'
    if (api.active?.has(id)) return 'Running'
    await api.GameDB.setGameLocalValue(id, fields[i], target[i])
    expected[i] = target[i]
  }
  if (!equal(pick(await api.GameDB.getGameLocal(id)), target)) return 'Restoring'
  const state = direction === 'undo' ? 'Managed' : 'Detached'
  await persist(api.PluginDB, key, { ...snapshot, state })
  return state
}

const eligible = (r, direction) => r.state === 'Restoring' ? r.direction === direction :
  direction === 'undo' ? r.state === 'Detached' && !!r.before : r.state === 'Managed'

async function runPlan(api, request, probe) {
  const { action, direction = 'restore' } = request
  if (!['check', 'preview', 'apply'].includes(action) || !['restore', 'undo'].includes(direction)) throw Error('invalid plan')
  const db = api.PluginDB
  const previous = await db.getValue('restoreBatch', null)
  const wasPaused = !!await db.getValue('restorePaused', false)
  const ids = Object.keys(await api.GameDB.getAllGames()).sort()
  const rows = []
  for (const id of ids) {
    if (!await db.getValue('internalGameId:' + id, null) && !await db.getValue('launchBackup:' + id, null) &&
        !await db.getValue('perGameWrapperBackup:' + id, null) && !await db.getValue('restoreJournal:' + id, null)) continue
    try { rows.push(await inspect(api, normalizeGuid(id), probe)) }
    catch { rows.push({ id, state: 'Conflict' }) }
  }
  const selected = rows.filter(r => eligible(r, direction) &&
    (direction !== 'undo' || previous?.ids?.includes(r.id)))
  const finalizeUndo = direction === 'undo' && wasPaused && previous?.ids?.length > 0 &&
    previous.ids.every(id => rows.some(r => r.id === id && r.state === 'Managed'))
  const token = digest([direction, previous, wasPaused, selected])
  if (action === 'apply') {
    if ((!selected.length && !finalizeUndo) || token !== request.token) throw Error('计划已变化或无安全条目，请重新预览')
    if (typeof api.GameDB.setGameLocalValue !== 'function') throw Error('需要字段级写入支持')
    await persist(db, 'restorePaused', true)
    if (direction === 'restore') {
      const ids = selected.map(r => r.id)
      // Retain unfinished members even when a later preview finds them busy or conflicted.
      if (previous && wasPaused) ids.push(...previous.ids)
      await persist(db, 'restoreBatch', { ids: [...new Set(ids)] })
    }
    const pending = new Set(wasPaused ? previous?.ids || [] : [])
    for (const row of selected) {
      try {
        if (api.validateRoute && !await api.validateRoute(row, direction).catch(() => false)) {
          row.state = 'Conflict'
          continue
        }
        const fresh = await inspect(api, row.id, (id, exe) => probe(id, exe, true))
        if (!equal(fresh, row)) { row.state = fresh.state === 'Running' ? 'Running' : 'Conflict'; continue }
        pending.add(row.id)
        row.state = await change(api, row, direction)
        if (row.state === 'Managed') pending.delete(row.id)
      } catch { row.state = 'Restoring' }
    }
    // A restart can occur between a verified undo and the batch checkpoint.
    for (const id of pending) {
      if (rows.some(r => r.id === id && r.state === 'Managed')) pending.delete(id)
    }
    await persist(db, 'restoreBatch', { ids: [...pending] })
    if (!pending.size) await persist(db, 'restorePaused', false)
  }
  const counts = { Managed: 0, Restoring: 0, Detached: 0, Conflict: 0, MissingBaseline: 0, Running: 0 }
  for (const r of rows) counts[r.state]++
  return { counts, token, direction, finalizeUndo, selected: selected.length, paused: !!await db.getValue('restorePaused', false),
    entries: action === 'check' ? [] : rows.map(({ id, state }) => ({ game_id: id, state })) }
}

module.exports = { runPlan, classify }
