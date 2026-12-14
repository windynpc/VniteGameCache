const assert = require('assert')
const fs = require('fs')
const os = require('os')
const path = require('path')

const tempRoot = fs.mkdtempSync(path.join(os.tmpdir(), 'vgc-cmd-watch-'))
const prevDataRoot = process.env.VGC_DATA_ROOT
process.env.VGC_DATA_ROOT = tempRoot

const pluginState = require('../src/VniteGameCache.Plugin/lib/state')
const saves = require('../src/VniteGameCache.Plugin/lib/saves')
const calls = []
let unblock
saves.appendVniteSavePath = async request => {
  calls.push(request.id)
  if (calls.length === 1) await new Promise(resolve => { unblock = resolve })
  return { success: true }
}
saves.probeVniteSaveCapability = async () => ({})
let migrations = 0
require('../src/VniteGameCache.Plugin/lib/migration').migrateSingleEntryToPerGameWrapper = async () => {
  migrations++
  return { ok: true }
}
const { scheduleControlCommands, stopControlCommands } = require('../src/VniteGameCache.Plugin/lib/commands')

async function main() {
  try {
    pluginState.apiRef = {
      PluginDB: {
        getValue: async (_k, def) => def,
        setValue: async () => {}
      },
      GameDB: {
        getAllGames: async () => ({})
      }
    }

    scheduleControlCommands()
    assert.ok(pluginState.controlCommandWatcher, 'fs.watch watcher should be initialized')
    assert.ok(pluginState.controlCommandInterval, 'fallback interval should be initialized')

    const commandsRoot = path.join(tempRoot, 'commands')
    const reqPath = path.join(commandsRoot, 'per-game-wrapper-request.json')
    const resPath = path.join(commandsRoot, 'per-game-wrapper-result.json')

    await new Promise(resolve => setTimeout(resolve, 300))
    const started = Date.now()
    fs.writeFileSync(reqPath, JSON.stringify({
      requested_utc: new Date().toISOString(), request_id: 'watch-test-1',
      action: 'unsupported-watch-probe'
    }), 'utf8')

    let received = false
    for (let i = 0; i < 40; i++) {
      if (fs.existsSync(resPath)) {
        received = true
        break
      }
      await new Promise(resolve => setTimeout(resolve, 50))
    }

    const elapsedMs = Date.now() - started
    assert.ok(received, `Expected command result via fs.watch within 2s (elapsed=${elapsedMs}ms)`)
    const payload = JSON.parse(fs.readFileSync(resPath, 'utf8'))
    assert.strictEqual(payload.request_id, 'watch-test-1')
    assert.strictEqual(payload.ok, false)

    const staleId = 'c'.repeat(32)
    const stalePath = path.join(commandsRoot, 'per-game-wrapper-' + staleId + '-request.json')
    const staleResult = stalePath.replace('-request.json', '-result.json')
    fs.writeFileSync(stalePath, JSON.stringify({
      request_id: staleId, action: 'migrate', requested_utc: new Date(Date.now() - 61000).toISOString()
    }))
    for (let i = 0; i < 60 && !fs.existsSync(staleResult); i++) await new Promise(resolve => setTimeout(resolve, 50))
    const stale = JSON.parse(fs.readFileSync(staleResult, 'utf8'))
    assert.strictEqual(stale.request_id, staleId)
    assert.strictEqual(stale.success, false)
    assert.strictEqual(stale.code, 'request_expired')
    assert.ok(!fs.existsSync(stalePath))
    assert.strictEqual(migrations, 0)

    // Verify paired per-request result files for concurrent per-game-wrapper-<id>-request.json items
    const reqIdA = 'a'.repeat(32)
    const reqIdB = 'b'.repeat(32)
    const reqPathA = path.join(commandsRoot, `per-game-wrapper-${reqIdA}-request.json`)
    const reqPathB = path.join(commandsRoot, `per-game-wrapper-${reqIdB}-request.json`)
    const resPathA = path.join(commandsRoot, `per-game-wrapper-${reqIdA}-result.json`)
    const resPathB = path.join(commandsRoot, `per-game-wrapper-${reqIdB}-result.json`)
    fs.writeFileSync(reqPathA, JSON.stringify({ requested_utc: new Date().toISOString(), request_id: reqIdA, action: 'unsupported-a' }), 'utf8')
    fs.writeFileSync(reqPathB, JSON.stringify({ requested_utc: new Date().toISOString(), request_id: reqIdB, action: 'unsupported-b' }), 'utf8')
    let bothReceived = false
    for (let i = 0; i < 60; i++) {
      if (fs.existsSync(resPathA) && fs.existsSync(resPathB)) {
        bothReceived = true
        break
      }
      await new Promise(resolve => setTimeout(resolve, 50))
    }
    assert.ok(bothReceived, 'Expected both paired per-game-wrapper-<id>-result.json files')
    const payloadA = JSON.parse(fs.readFileSync(resPathA, 'utf8'))
    const payloadB = JSON.parse(fs.readFileSync(resPathB, 'utf8'))
    assert.strictEqual(payloadA.request_id, reqIdA)
    assert.strictEqual(payloadB.request_id, reqIdB)
    assert.strictEqual(payloadA.action, 'unsupported-a')
    assert.strictEqual(payloadB.action, 'unsupported-b')
    assert.ok(!fs.existsSync(reqPathA) && !fs.existsSync(reqPathB), 'Processed request files should be removed')

    for (const id of ['1', '2']) {
      fs.writeFileSync(path.join(commandsRoot, 'set-save-path-' + id.repeat(32) + '-request.json'), JSON.stringify({ id }))
    }
    for (let i = 0; i < 40 && !unblock; i++) await new Promise(resolve => setTimeout(resolve, 50))
    assert.ok(unblock)
    const draining = stopControlCommands()
    assert.ok(draining)
    unblock()
    await draining
    assert.deepStrictEqual(calls.sort(), ['1', '2'])
    assert.ok(!fs.readdirSync(commandsRoot).some(name => name.startsWith('set-save-path-')))
    assert.strictEqual(pluginState.controlCommandWatcher, null)
    assert.strictEqual(pluginState.controlCommandInterval, null)
    assert.strictEqual(pluginState.controlCommandDebounce, null)
    console.log(`plugin-commands-watch.test.js passed in ${elapsedMs}ms`)
  } finally {
    stopControlCommands()
    pluginState.apiRef = null
    if (prevDataRoot === undefined) delete process.env.VGC_DATA_ROOT
    else process.env.VGC_DATA_ROOT = prevDataRoot
    fs.rmSync(tempRoot, { recursive: true, force: true })
  }
}

main().catch((error) => {
  console.error(error)
  process.exit(1)
})
