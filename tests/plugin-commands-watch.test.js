const assert = require('assert')
const fs = require('fs')
const os = require('os')
const path = require('path')

const tempRoot = fs.mkdtempSync(path.join(os.tmpdir(), 'vgc-cmd-watch-'))
const prevDataRoot = process.env.VGC_DATA_ROOT
process.env.VGC_DATA_ROOT = tempRoot

const pluginState = require('../src/VniteGameCache.Plugin/lib/state')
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
      request_id: 'watch-test-1',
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

    stopControlCommands()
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
