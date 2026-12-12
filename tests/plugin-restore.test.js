const assert = require('node:assert/strict')
const path = require('path')
const { runPlan } = require('../src/VniteGameCache.Plugin/lib/restore-plan')
const { guardRouteWrite } = require('../src/VniteGameCache.Plugin/lib/route-guard')
const state = require('../src/VniteGameCache.Plugin/lib/state')
const id = '11111111-1111-4111-8111-111111111111'
const root = path.resolve('fixture')
const shared = path.join(root, 'shared', 'Wrapper.exe')
const single = path.join(root, id, 'Wrapper.exe')
const link = path.join(root, id + '.lnk')
const exe = path.join(root, 'Game.exe')

function doc(target, monitor, kind) {
  const config = { monitorMode: kind, monitorPath: monitor }
  return { _id: id, path: { gamePath: target, savePaths: ['new-save'] }, launcher: {
    mode: 'file', useMagpie: true, fileConfig: { path: target, args: [], ...config },
    scriptConfig: { command: [], workingDirectory: path.dirname(kind === 'process' ? shared : monitor), ...config }
  } }
}

function fixture() {
  const before = doc(link, single, 'file')
  const original = doc(exe, exe, 'file')
  original.path.savePaths = ['old-save']
  original.launcher.useMagpie = false
  const values = {
    wrapperLauncherPath: shared, launcherShortcutRoot: root,
    ['launchBackup:' + id]: { game_id: id, local_doc: original },
    ['perGameWrapperBackup:' + id]: { game_id: id, local_doc: doc(link, 'Wrapper', 'process'),
      state: 'migrated', migrated_shortcut_path: link, per_game_wrapper_exe: single }
  }
  const local = structuredClone(before)
  const api = {
    PluginDB: {
      getValue: async (k, d) => structuredClone(values[k] ?? d),
      setValue: async (k, v) => { values[k] = structuredClone(v) }
    },
    GameDB: {
      getAllGames: async () => ({ [id]: {} }),
      getGameLocal: async () => structuredClone(local),
      setGameLocalValue: async (game, key, value) => {
        assert.equal(game, id)
        assert.equal(values.restorePaused, true)
        assert.equal(values['restoreJournal:' + id].state, 'Restoring')
        const parts = key.split('.')
        const last = parts.pop()
        parts.reduce((o, k) => o[k], local)[last] = value
      }
    }
  }
  state.apiRef = api
  const run = (action, direction = 'restore', token, probe = () => 'stopped') =>
    runPlan(api, { action, direction, token }, probe)
  const apply = async (direction = 'restore') => run('apply', direction, (await run('preview', direction)).token)
  return { api, values, local, before, run, apply }
}

async function test() {
  const { api, local, values, run, apply, before } = fixture()
  const pristine = structuredClone(values)
  assert.equal((await run('check')).counts.Managed, 1)
  assert.equal((await run('preview')).selected, 1)
  assert.deepEqual(pristine, values)
  assert.deepEqual(local, before)
  const write = api.GameDB.setGameLocalValue
  let calls = 0
  api.GameDB.setGameLocalValue = async (...args) => {
    if (++calls === 2) throw Error('interrupted')
    await write(...args)
  }
  assert.equal((await apply()).counts.Restoring, 1)
  assert.equal((await run('check')).counts.Restoring, 1)
  await assert.rejects(guardRouteWrite(async () => {})())
  assert.equal((await apply()).counts.Detached, 1)
  assert.equal(local.launcher.fileConfig.path, exe)
  assert.equal(local.launcher.fileConfig.monitorPath, exe)
  assert.deepEqual(local.path.savePaths, ['new-save'])
  assert.equal(local.launcher.useMagpie, true)
  assert.equal((await run('preview')).selected, 0)
  local.notes = 'user'
  assert.equal((await apply('undo')).counts.Managed, 1)
  assert.deepEqual(local, { ...before, notes: 'user' })
  assert.equal(values.restorePaused, false)
  for (const status of ['running', 'unknown']) {
    const r = await run('preview', 'restore', null, () => status)
    assert.equal(r.counts[status === 'running' ? 'Running' : 'Conflict'], 1)
    assert.equal(r.selected, 0)
  }
  const token = (await run('preview')).token
  local.launcher.fileConfig.args = ['user']
  await assert.rejects(run('apply', 'restore', token))
  assert.equal((await run('check')).counts.Conflict, 1)
  const empty = fixture()
  empty.values['launchBackup:' + id].local_doc.launcher.fileConfig.path = ''
  assert.equal((await empty.run('preview')).counts.MissingBaseline, 1)
  delete empty.values['launchBackup:' + id]
  assert.equal((await empty.run('preview')).selected, 0)
  const changed = fixture()
  changed.api.validateRoute = async () => false
  assert.equal((await changed.apply()).counts.Conflict, 1)
  assert.deepEqual(changed.local, changed.before)
  // A second eligible entry disappears during preflight. Only the completed one belongs in undo.
  const batch = fixture()
  const other = '22222222-2222-4222-8222-222222222222'
  const clone = obj => JSON.parse(JSON.stringify(obj).replaceAll(id, other))
  const second = clone(batch.before)
  Object.assign(batch.values, clone(batch.values))
  batch.api.GameDB.getAllGames = async () => ({ [id]: {}, [other]: {} })
  batch.api.GameDB.getGameLocal = async key => structuredClone(key === id ? batch.local : second)
  batch.api.validateRoute = async r => r.id !== other
  const partial = await batch.apply()
  assert.equal(partial.counts.Detached, 1)
  assert.equal(partial.counts.Conflict, 1)
  assert.deepEqual(batch.values.restoreBatch.ids, [id])
  assert.equal((await batch.apply('undo')).paused, false)
  assert.deepEqual(second, clone(batch.before))
  const failedReadback = fixture()
  failedReadback.api.GameDB.setGameLocalValue = async () => {}
  assert.equal((await failedReadback.apply()).counts.Conflict, 1)
  assert.equal((await failedReadback.run('check')).counts.Restoring, 1)
  console.log('restore plan tests passed')
}
test().catch(error => { console.error(error); process.exitCode = 1 })
