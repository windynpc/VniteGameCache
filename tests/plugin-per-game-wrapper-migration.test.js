const assert = require('assert')
const { EventEmitter } = require('events')
const fs = require('fs')
const os = require('os')
const path = require('path')
const {
  MANIFEST_FILE_NAME,
  REQUIRED_RUNTIME_FILES,
  collectSameBuildRuntimeFiles,
  commandLineMatchesGameId,
  probeWrapperProcessState,
  readShortcutInfo,
  writeShortcut,
  migrateEntryToPerGameWrapper,
  migrateEntryTransaction,
  upgradePerGameWrapper,
  upgradePerGameWrapperSafe,
  rollbackEntryFromPerGameWrapper,
  rollbackEntryTransaction
} = require('../src/VniteGameCache.Plugin/per-game-wrapper-migration.js')

function makeFixtureBin(dir, versionTag) {
  fs.mkdirSync(path.join(dir, 'runtimes', 'win-x64', 'native'), { recursive: true })
  fs.mkdirSync(path.join(dir, 'runtimes', 'linux-x64', 'native'), { recursive: true })
  fs.mkdirSync(path.join(dir, 'integrations', 'mtool'), { recursive: true })

  for (const name of REQUIRED_RUNTIME_FILES) {
    fs.writeFileSync(path.join(dir, name), `${name}:${versionTag}`, 'utf8')
  }
  fs.writeFileSync(path.join(dir, 'runtimes', 'win-x64', 'native', 'e_sqlite3.dll'), `native:${versionTag}`, 'utf8')
  // Excluded files
  fs.writeFileSync(path.join(dir, 'runtimes', 'linux-x64', 'native', 'libe_sqlite3.so'), 'linux', 'utf8')
  fs.writeFileSync(path.join(dir, 'VniteGameCache.Wrapper.exe.bak-old'), 'bak', 'utf8')
  fs.writeFileSync(path.join(dir, 'VniteGameCache.Wrapper.pdb'), 'pdb', 'utf8')
  fs.writeFileSync(path.join(dir, 'VniteGameCache.ControlPanel.exe'), 'cp', 'utf8')
  fs.writeFileSync(path.join(dir, 'VniteGameCache.TestGame.exe'), 'tg', 'utf8')
  fs.writeFileSync(path.join(dir, 'integrations', 'mtool', 'bridge.js'), 'bridge', 'utf8')
}

const root = fs.mkdtempSync(path.join(os.tmpdir(), 'vgc-per-game-wrapper-'))
main().catch((error) => {
  console.error(error)
  process.exit(1)
})

async function main() {
try {
  const binV1 = path.join(root, 'bin-v1')
  const binV2 = path.join(root, 'bin-v2')
  const wrappersRoot = path.join(root, 'wrappers')
  const shortcutRoot = path.join(root, 'launchers')
  makeFixtureBin(binV1, 'v1')
  makeFixtureBin(binV2, 'v2')

  // 1. Collect excludes ControlPanel, TestGame, .bak*, .pdb, integrations, non-win-x64 runtimes
  const collected = collectSameBuildRuntimeFiles(binV1)
  const rels = collected.map((c) => c.relative_path)
  assert(rels.includes('VniteGameCache.Wrapper.exe'))
  assert(rels.includes('runtimes/win-x64/native/e_sqlite3.dll'))
  assert(!rels.some((r) => r.includes('.bak-') || r.endsWith('.pdb') || r.includes('ControlPanel') || r.includes('TestGame') || r.includes('integrations') || r.includes('linux-x64')))

  // 2. Migrate entry with existing legacy .lnk and user fields
  const gameId = '11111111-1111-4111-8111-111111111101'
  const legacyShortcut = path.join(shortcutRoot, 'legacy.lnk')
  const legacyWrapperExe = path.join(binV1, 'VniteGameCache.Wrapper.exe')
  writeShortcut({
    shortcutPath: legacyShortcut,
    targetPath: legacyWrapperExe,
    argumentsText: `--game-id=${gameId}`,
    workingDirectory: binV1,
    description: 'legacy'
  })

  const legacyLocalDoc = {
    _id: gameId,
    path: { gamePath: legacyShortcut, savePaths: ['D:\\Saves\\G1'], screenshotPath: 'D:\\Shots\\G1' },
    launcher: {
      mode: 'file',
      fileConfig: { path: legacyShortcut, args: [], monitorMode: 'process', monitorPath: 'VniteGameCache.Wrapper' },
      urlConfig: { url: '', browserPath: '', monitorMode: 'process', monitorPath: '' },
      scriptConfig: { workingDirectory: binV1, command: [], monitorMode: 'process', monitorPath: 'VniteGameCache.Wrapper' },
      useMagpie: true
    },
    utils: { markPath: 'D:\\Games\\G1', rootPath: 'D:\\Games\\G1' }
  }

  const migrated = migrateEntryToPerGameWrapper({
    gameId,
    displayName: 'Test Game 1',
    localDoc: legacyLocalDoc,
    sourceBinDir: binV1,
    wrappersRoot,
    shortcutRoot
  })

  const expectedExe = path.join(wrappersRoot, gameId, 'VniteGameCache.Wrapper.exe')
  assert.strictEqual(migrated.deployment.wrapper_exe_path, expectedExe)
  assert(fs.existsSync(path.join(wrappersRoot, gameId, MANIFEST_FILE_NAME)))
  assert.strictEqual(migrated.next_local_doc.launcher.fileConfig.monitorMode, 'file')
  assert.strictEqual(migrated.next_local_doc.launcher.fileConfig.monitorPath, expectedExe)
  assert.strictEqual(migrated.next_local_doc.launcher.scriptConfig.workingDirectory, path.join(wrappersRoot, gameId))
  assert.deepStrictEqual(migrated.next_local_doc.path.savePaths, ['D:\\Saves\\G1'])
  assert.strictEqual(migrated.next_local_doc.path.screenshotPath, 'D:\\Shots\\G1')
  assert.strictEqual(migrated.next_local_doc.launcher.useMagpie, true)

  const migratedLnk = readShortcutInfo(migrated.shortcut_path)
  assert.strictEqual(migratedLnk.TargetPath.toLowerCase(), expectedExe.toLowerCase())
  assert.strictEqual(migratedLnk.Arguments, `--game-id=${gameId}`)

  // 3. Upgrade in place (path stays identical, fingerprint & dll sha256 change)
  const upgraded = upgradePerGameWrapper({ gameId, sourceBinDir: binV2, wrappersRoot })
  assert.strictEqual(upgraded.wrapper_exe_path, expectedExe)
  assert.strictEqual(upgraded.upgraded, true)
  assert.notStrictEqual(upgraded.before_dll_sha256, upgraded.after_dll_sha256)
  assert.strictEqual(fs.readFileSync(path.join(wrappersRoot, gameId, 'VniteGameCache.Wrapper.dll'), 'utf8'), 'VniteGameCache.Wrapper.dll:v2')

  // 4. Rollback safety check refuses deleting non-manifest directory
  const unsafeDir = path.join(root, 'unsafe-dir')
  fs.mkdirSync(unsafeDir, { recursive: true })
  assert.throws(() => {
    rollbackEntryFromPerGameWrapper({
      backup: { ...migrated.backup, per_game_wrapper_dir: unsafeDir },
      removePerGameWrapperDir: true
    })
  }, /Refusing to delete directory/)
  assert(fs.existsSync(unsafeDir))

  // 5. Real rollback restores original localDoc, restores legacy .lnk, and deletes per-game wrapper dir
  const rolledBack = rollbackEntryFromPerGameWrapper({ backup: migrated.backup, removePerGameWrapperDir: true })
  assert.deepStrictEqual(rolledBack.restored_local_doc, legacyLocalDoc)
  assert.strictEqual(rolledBack.removed_per_game_wrapper_dir, true)
  assert(!fs.existsSync(path.join(wrappersRoot, gameId)))
  const restoredLnk = readShortcutInfo(legacyShortcut)
  assert.strictEqual(restoredLnk.TargetPath.toLowerCase(), legacyWrapperExe.toLowerCase())
  assert.strictEqual(restoredLnk.Arguments, `--game-id=${gameId}`)

  await runTransactionAndPluginTests(root, binV1, binV2)
  await runCodexReviewRegressionTests(root, binV1, binV2)

  const { recoverStoppedRuntimeSession } = require('../src/VniteGameCache.Plugin/index.js').__test
  const session = { game_id: 'fixture', session_id: 'old' }
  const calls = []
  const recover = async (candidate) => calls.push(candidate.session_id)
  assert.strictEqual(await recoverStoppedRuntimeSession(session, () => true, async () => 'stopped', recover), true)
  for (const state of ['running', 'unknown']) {
    assert.strictEqual(await recoverStoppedRuntimeSession(session, () => true, async () => state, recover), false)
  }
  let sameLaunch = true
  assert.strictEqual(await recoverStoppedRuntimeSession(session, () => sameLaunch, async () => {
    sameLaunch = false // game:launched while the stopped probe is pending
    return 'stopped'
  }, recover), false)
  assert.strictEqual(await recoverStoppedRuntimeSession(session, () => false, async () => 'stopped', recover), false)
  assert.deepStrictEqual(calls, ['old'])

  console.log('plugin-per-game-wrapper-migration.test.js: all assertions passed')
} finally {
  fs.rmSync(root, { recursive: true, force: true })
}
}

async function runTransactionAndPluginTests(root, binV1, binV2) {
  const txWrappers = path.join(root, 'tx-wrappers')
  const txShortcuts = path.join(root, 'tx-launchers')
  const gameId = '22222222-2222-4222-8222-222222222202'
  const legacyShortcut = path.join(txShortcuts, 'legacy-tx.lnk')
  const legacyWrapperExe = path.join(binV1, 'VniteGameCache.Wrapper.exe')
  writeShortcut({
    shortcutPath: legacyShortcut,
    targetPath: legacyWrapperExe,
    argumentsText: `--game-id=${gameId}`,
    workingDirectory: binV1,
    description: 'legacy-tx'
  })
  const legacyLocalDoc = {
    _id: gameId,
    path: { gamePath: legacyShortcut, savePaths: ['D:\\Saves\\G2'], screenshotPath: '' },
    launcher: {
      mode: 'file',
      fileConfig: { path: legacyShortcut, args: [], monitorMode: 'process', monitorPath: 'VniteGameCache.Wrapper' },
      urlConfig: { url: '', browserPath: '', monitorMode: 'process', monitorPath: '' },
      scriptConfig: { workingDirectory: binV1, command: [], monitorMode: 'process', monitorPath: 'VniteGameCache.Wrapper' },
      useMagpie: false
    },
    utils: { markPath: 'D:\\Games\\G2', rootPath: 'D:\\Games\\G2' }
  }

  // 6. Backup-first ordering & mid-flight GameDB failure -> compensating restore -> retry succeeds
  let storedBackup = null
  let currentLocalDoc = JSON.parse(JSON.stringify(legacyLocalDoc))
  const events = []
  await assert.rejects(async () => {
    await migrateEntryTransaction({
      gameId,
      displayName: 'Tx Game',
      localDoc: currentLocalDoc,
      sourceBinDir: binV1,
      wrappersRoot: txWrappers,
      shortcutRoot: txShortcuts,
      existingBackup: storedBackup,
      persistBackup: async (snapshot) => {
        events.push(`backup:${snapshot.state}`)
        // Assert wrapper dir does not exist yet when initial 'migrating' snapshot is saved.
        if (snapshot.state === 'migrating') {
          assert(!fs.existsSync(path.join(txWrappers, gameId)))
        }
        storedBackup = JSON.parse(JSON.stringify(snapshot))
      },
      beforeWriteGameLocal: async () => {
        events.push('beforeWriteGameLocal')
        // At this moment .lnk was rewritten; simulate GameDB write failure next.
        assert.strictEqual(
          readShortcutInfo(legacyShortcut).TargetPath.toLowerCase(),
          path.join(txWrappers, gameId, 'VniteGameCache.Wrapper.exe').toLowerCase()
        )
      },
      writeGameLocal: async (_id, doc) => {
        if (doc.launcher?.fileConfig?.monitorMode === 'file') {
          throw new Error('Simulated GameDB write failure')
        }
        currentLocalDoc = JSON.parse(JSON.stringify(doc))
      },
      isGameRunning: async () => false
    })
  }, /Simulated GameDB write failure/)

  assert.strictEqual(events[0], 'backup:migrating')
  assert.strictEqual(storedBackup.state, 'migrating_failed')
  assert.strictEqual(storedBackup.local_doc.launcher.fileConfig.monitorPath, 'VniteGameCache.Wrapper')
  // Compensating restore returned .lnk to legacyWrapperExe
  assert.strictEqual(readShortcutInfo(legacyShortcut).TargetPath.toLowerCase(), legacyWrapperExe.toLowerCase())

  // Retry succeeds and preserves original pre-migration local_doc
  const retried = await migrateEntryTransaction({
    gameId,
    displayName: 'Tx Game',
    localDoc: currentLocalDoc,
    sourceBinDir: binV1,
    wrappersRoot: txWrappers,
    shortcutRoot: txShortcuts,
    existingBackup: storedBackup,
    persistBackup: async (snapshot) => {
      storedBackup = JSON.parse(JSON.stringify(snapshot))
    },
    writeGameLocal: async (_id, doc) => {
      currentLocalDoc = JSON.parse(JSON.stringify(doc))
    },
    verifyGameLocal: async (_id, expected) => currentLocalDoc.launcher.fileConfig.monitorPath === expected.launcher.fileConfig.monitorPath,
    isGameRunning: async () => false
  })
  assert.strictEqual(retried.ok, true)
  assert.strictEqual(storedBackup.state, 'migrated')
  assert.strictEqual(storedBackup.local_doc.launcher.fileConfig.monitorPath, 'VniteGameCache.Wrapper')
  assert.strictEqual(
    currentLocalDoc.launcher.fileConfig.monitorPath.toLowerCase(),
    path.join(txWrappers, gameId, 'VniteGameCache.Wrapper.exe').toLowerCase()
  )

  // 7. Upgrade while running is deferred, then succeeds once stopped
  const deferred = await upgradePerGameWrapperSafe({
    gameId,
    sourceBinDir: binV2,
    wrappersRoot: txWrappers,
    isGameRunning: async () => true
  })
  assert.strictEqual(deferred.deferred, true)
  assert.strictEqual(deferred.reason, 'game_running')
  assert.strictEqual(fs.readFileSync(path.join(txWrappers, gameId, 'VniteGameCache.Wrapper.dll'), 'utf8'), 'VniteGameCache.Wrapper.dll:v1')

  const applied = await upgradePerGameWrapperSafe({
    gameId,
    sourceBinDir: binV2,
    wrappersRoot: txWrappers,
    isGameRunning: async () => false
  })
  assert.strictEqual(applied.deferred, false)
  assert.strictEqual(applied.upgraded, true)
  assert.strictEqual(fs.readFileSync(path.join(txWrappers, gameId, 'VniteGameCache.Wrapper.dll'), 'utf8'), 'VniteGameCache.Wrapper.dll:v2')

  // 8. Rollback safety: if GameDB write fails during rollback, keep per-game dir and backup intact!
  await assert.rejects(async () => {
    await rollbackEntryTransaction({
      gameId,
      backup: storedBackup,
      writeGameLocal: async () => {
        throw new Error('Simulated rollback GameDB failure')
      },
      clearBackup: async () => {
        storedBackup = null
      },
      isGameRunning: async () => false
    })
  }, /Simulated rollback GameDB failure/)
  assert(fs.existsSync(path.join(txWrappers, gameId)))
  assert(storedBackup !== null)

  // Real rollback succeeds and removes per-game dir after verifying restore
  const txRolledBack = await rollbackEntryTransaction({
    gameId,
    backup: storedBackup,
    writeGameLocal: async (_id, doc) => {
      currentLocalDoc = JSON.parse(JSON.stringify(doc))
    },
    verifyGameLocal: async (_id, expected) => currentLocalDoc.launcher.fileConfig.monitorPath === expected.launcher.fileConfig.monitorPath,
    clearBackup: async () => {
      storedBackup = null
    },
    isGameRunning: async () => false
  })
  assert.strictEqual(txRolledBack.ok, true)
  assert.strictEqual(txRolledBack.removed_per_game_wrapper_dir, true)
  assert(!fs.existsSync(path.join(txWrappers, gameId)))
  assert.strictEqual(storedBackup, null)
  assert.strictEqual(currentLocalDoc.launcher.fileConfig.monitorPath, 'VniteGameCache.Wrapper')

  // 9. Real index.js plugin integration (mock Vnite API + isolated VGC_DATA_ROOT)
  const vgcDataRoot = path.join(root, 'vgc-data')
  const prevVgcDataRoot = process.env.VGC_DATA_ROOT
  process.env.VGC_DATA_ROOT = vgcDataRoot
  try {
    const plugin = require('../src/VniteGameCache.Plugin/index.js')
    const g1 = '33333333-3333-4333-8333-333333333303'
    const g2 = '44444444-4444-4444-8444-444444444404'
    const pluginShortcutRoot = path.join(vgcDataRoot, 'launchers')
    const l1 = path.join(pluginShortcutRoot, 'g1.lnk')
    const l2 = path.join(pluginShortcutRoot, 'g2.lnk')
    writeShortcut({ shortcutPath: l1, targetPath: legacyWrapperExe, argumentsText: `--game-id=${g1}`, workingDirectory: binV1 })
    writeShortcut({ shortcutPath: l2, targetPath: legacyWrapperExe, argumentsText: `--game-id=${g2}`, workingDirectory: binV1 })

    const pluginStore = new Map([
      ['wrapperLauncherPath', legacyWrapperExe],
      ['agentStubPath', path.join(binV1, 'VniteGameCache.Agent.exe')],
      ['launcherShortcutRoot', pluginShortcutRoot],
      ['autoAdoptExistingOnActivate', false],
      ['autoRunValidationOnActivate', true],
      ['testExecutablePath', 'fixture.exe'],
      ['testWorkingDirectory', binV1],
      ['testArgumentsRaw', '--sleep-ms 1'],
      ['existingVniteAdoptRoots', 'D:\\Games']
    ])
    const gameDocs = {
      [g1]: { _id: g1, metadata: { name: 'Mock Game 1' } },
      [g2]: { _id: g2, metadata: { name: 'Mock Game 2' } }
    }
    const gameLocals = new Map([
      [g1, {
        _id: g1,
        path: { gamePath: l1, savePaths: [], screenshotPath: '' },
        launcher: {
          mode: 'file',
          fileConfig: { path: l1, args: [], monitorMode: 'process', monitorPath: 'VniteGameCache.Wrapper' },
          urlConfig: { url: '', browserPath: '', monitorMode: 'process', monitorPath: '' },
          scriptConfig: { workingDirectory: binV1, command: [], monitorMode: 'process', monitorPath: 'VniteGameCache.Wrapper' },
          useMagpie: false
        },
        utils: { markPath: 'D:\\Games\\G1', rootPath: 'D:\\Games\\G1' }
      }],
      [g2, {
        _id: g2,
        path: { gamePath: l2, savePaths: [], screenshotPath: '' },
        launcher: {
          mode: 'file',
          fileConfig: { path: l2, args: [], monitorMode: 'process', monitorPath: 'VniteGameCache.Wrapper' },
          urlConfig: { url: '', browserPath: '', monitorMode: 'process', monitorPath: '' },
          scriptConfig: { workingDirectory: binV1, command: [], monitorMode: 'process', monitorPath: 'VniteGameCache.Wrapper' },
          useMagpie: false
        },
        utils: { markPath: 'D:\\Games\\G2', rootPath: 'D:\\Games\\G2' }
      }]
    ])

    const ipcHandlers = new Map()
    const keysRead = new Set()
    const eventBus = new EventEmitter()
    const mockApi = {
      PluginDB: {
        getValue: async (k, fallback) => {
          keysRead.add(k)
          return pluginStore.has(k) ? pluginStore.get(k) : fallback
        },
        setValue: async (k, v) => {
          if (v === null || v === undefined) pluginStore.delete(k)
          else pluginStore.set(k, JSON.parse(JSON.stringify(v)))
        }
      },
      GameDB: {
        getAllGames: async () => gameDocs,
        getGame: async (id) => gameDocs[id] || null,
        getGameLocal: async (id) => JSON.parse(JSON.stringify(gameLocals.get(id) || null)),
        setGameLocal: async (id, doc) => {
          gameLocals.set(id, JSON.parse(JSON.stringify(doc)))
        },
        setGameLocalValue: async () => {}
      },
      ConfigDB: {
        getConfigLocalValue: async () => ({}),
        setConfigLocalValue: async () => {},
        getConfigValue: async () => ({}),
        setConfigValue: async () => {}
      },
      ipc: {
        handle: (ch, fn) => ipcHandlers.set(ch, fn),
        removeHandler: (ch) => ipcHandlers.delete(ch)
      },
      eventBus
    }

    await plugin.activate(mockApi)
    const hidden = ['testExecutablePath', 'testWorkingDirectory', 'testArgumentsRaw', 'autoRunValidationOnActivate']
    const configuration = require('../src/VniteGameCache.Plugin/package.json').configuration
    assert(hidden.every(key => !configuration.some(setting => setting.id === key)))
    assert.strictEqual(pluginStore.get('autoRunValidationOnActivate'), false)
    const validation = ipcHandlers.get('vgc:test-launch')
    assert.strictEqual(typeof validation, 'function')
    const requestId = require('crypto').randomUUID()
    const requestPath = path.join(os.tmpdir(), 'vgc-launch-' + requestId + '.json')
    try {
      await assert.rejects(() => validation(null, {
        wrapper_launcher_path: path.join(root, 'missing-validation-wrapper.exe'),
        request_id: requestId
      }), /ENOENT/)
      assert(hidden.every(key => keysRead.has(key)))
      const request = JSON.parse(fs.readFileSync(requestPath, 'utf8'))
      assert.strictEqual(request.executable_path, 'fixture.exe')
      assert.strictEqual(request.working_directory, binV1)
      assert.deepStrictEqual(request.arguments, ['--sleep-ms', '1'])
    } finally {
      fs.rmSync(requestPath, { force: true })
    }
    assert(ipcHandlers.has('vgc:per-game-wrapper-migrate'))
    assert(ipcHandlers.has('vgc:per-game-wrapper-upgrade'))
    assert(ipcHandlers.has('vgc:per-game-wrapper-rollback'))

    // Reject missing or bulk game_id
    await assert.rejects(() => plugin.__test.migrateSingleEntryToPerGameWrapper({}), /Explicit single/)
    await assert.rejects(() => plugin.__test.migrateSingleEntryToPerGameWrapper({ game_ids: [g1, g2] }), /Explicit single/)

    // Migrate g1 only -> g2 untouched
    const m1 = await plugin.__test.migrateSingleEntryToPerGameWrapper({ game_id: g1 })
    assert.strictEqual(m1.ok, true)
    const g1ExpectedExe = path.join(vgcDataRoot, 'wrappers', g1, 'VniteGameCache.Wrapper.exe')
    assert.strictEqual(gameLocals.get(g1).launcher.fileConfig.monitorPath.toLowerCase(), g1ExpectedExe.toLowerCase())
    assert.strictEqual(gameLocals.get(g2).launcher.fileConfig.monitorPath, 'VniteGameCache.Wrapper')

    // Legacy migrateLaunchRoutes must NOT revert g1 back to 'VniteGameCache.Wrapper'
    await plugin.__test.migrateLaunchRoutes({ apply: true })
    assert.strictEqual(gameLocals.get(g1).launcher.fileConfig.monitorPath.toLowerCase(), g1ExpectedExe.toLowerCase())

    // Simulate g1 running -> upgrade defers -> emit game:stopped -> auto-upgrades!
    eventBus.emit('game:launched', { gameId: g1 })
    const u1 = await plugin.__test.upgradeSingleEntryPerGameWrapper({ game_id: g1, source_bin_dir: binV2 })
    assert.strictEqual(u1.deferred, true)
    assert.strictEqual(fs.readFileSync(path.join(vgcDataRoot, 'wrappers', g1, 'VniteGameCache.Wrapper.dll'), 'utf8'), 'VniteGameCache.Wrapper.dll:v1')

    eventBus.emit('game:stopped', { gameId: g1 })
    await new Promise((r) => setTimeout(r, 2200))
    assert.strictEqual(fs.readFileSync(path.join(vgcDataRoot, 'wrappers', g1, 'VniteGameCache.Wrapper.dll'), 'utf8'), 'VniteGameCache.Wrapper.dll:v2')

    // v1 -> v2 -> v1 with one immutable initial snapshot and two shared releases.
    fs.writeFileSync(path.join(binV1, 'VGC.Launcher.exe'), 'stub')
    const thin = await plugin.__test.migrateSingleEntryToPerGameWrapper({ game_id: g1, route: 'v2' })
    const target = path.join(vgcDataRoot, 'launchers-v2', g1, 'VGC.Launcher.exe')
    assert.strictEqual(thin.wrapper_exe_path, target)
    assert.strictEqual(thin.retired, true)
    assert.deepStrictEqual(fs.readdirSync(path.dirname(target)), ['VGC.Launcher.exe'])
    assert.deepStrictEqual(thin.backup.original_shortcut, m1.backup.original_shortcut)
    assert.deepStrictEqual(thin.backup.local_doc, m1.backup.local_doc)
    assert.strictEqual(gameLocals.get(g1).launcher.fileConfig.monitorPath, target)
    const runtime = require('../src/VniteGameCache.Plugin/lib/shared-runtime')
    const initial = runtime.readBuild()
    const stamp = fs.statSync(target).mtimeMs
    await assert.rejects(() => ipcHandlers.get('vgc:shared-runtime-upgrade')(null, {}), /scope/)
    const upgraded = await ipcHandlers.get('vgc:shared-runtime-upgrade')(null, { scope: 'shared', source_bin_dir: binV2 })
    assert.notStrictEqual(runtime.readBuild(), initial)
    assert.strictEqual(runtime.readBuild(), upgraded.build_fingerprint)
    assert.strictEqual(fs.statSync(target).mtimeMs, stamp)
    assert(fs.existsSync(path.join(vgcDataRoot, 'runtime/releases', initial, 'VniteGameCache.Wrapper.dll')))
    // A damaged retained release must never replace the active pointer.
    const retained = path.join(vgcDataRoot, 'runtime/releases', initial, 'VniteGameCache.Wrapper.dll')
    const saved = fs.readFileSync(retained)
    fs.writeFileSync(retained, 'corrupt')
    await assert.rejects(() => ipcHandlers.get('vgc:shared-runtime-upgrade')(null, {
      scope: 'shared', source_bin_dir: binV1
    }), /checksum mismatch/)
    assert.strictEqual(runtime.readBuild(), upgraded.build_fingerprint)
    fs.writeFileSync(retained, saved)
    for (const id of ['../escape', '00000000-0000-0000-0000-000000000000', 'AAAAAAAA-AAAA-AAAA-AAAA-AAAAAAAAAAAA']) {
      assert.throws(() => runtime.thinPath(id), /Invalid game ID/)
    }
    const probe = require('../src/VniteGameCache.Plugin/per-game-wrapper-migration').probeWrapperProcessState
    const queryProcesses = () => [{ ProcessId: 42, Name: 'VGC.Launcher.exe', ExecutablePath: target }]
    assert.strictEqual(probe({ gameId: g1, queryProcesses }).state, 'running')
    assert.strictEqual(probe({ gameId: g2, queryProcesses }).state, 'stopped')
    const back = await plugin.__test.migrateSingleEntryToPerGameWrapper({ game_id: g1, route: 'v1' })
    assert.deepStrictEqual(back.backup.original_shortcut, m1.backup.original_shortcut)
    assert.strictEqual(back.retired, true)
    assert(!fs.existsSync(target))

    // Rollback g1 -> restores legacy .lnk & monitorPath, removes per-game dir
    const r1 = await plugin.__test.rollbackSingleEntryFromPerGameWrapper({ game_id: g1 })
    assert.strictEqual(r1.ok, true)
    assert.strictEqual(r1.removed_per_game_wrapper_dir, true)
    assert.strictEqual(gameLocals.get(g1).launcher.fileConfig.monitorPath, 'VniteGameCache.Wrapper')
    assert(!fs.existsSync(path.join(vgcDataRoot, 'wrappers', g1)))

    await plugin.deactivate(mockApi)
  } finally {
    if (prevVgcDataRoot === undefined) delete process.env.VGC_DATA_ROOT
    else process.env.VGC_DATA_ROOT = prevVgcDataRoot
  }
}

async function runCodexReviewRegressionTests(root, binV1, binV2) {
  // 10. Migrate -> Corrupt .lnk & delete Wrapper.dll -> Repair -> Rollback -> Legacy .lnk restored & target exists
  const repairWrappers = path.join(root, 'repair-wrappers')
  const repairShortcuts = path.join(root, 'repair-launchers')
  const gRepair = '55555555-5555-4555-8555-555555555505'
  const legacyShortcut = path.join(repairShortcuts, 'repair-legacy.lnk')
  const legacyWrapperExe = path.join(binV1, 'VniteGameCache.Wrapper.exe')
  writeShortcut({
    shortcutPath: legacyShortcut,
    targetPath: legacyWrapperExe,
    argumentsText: `--game-id=${gRepair}`,
    workingDirectory: binV1,
    description: 'repair-legacy'
  })

  let repairBackup = null
  let repairLocalDoc = {
    _id: gRepair,
    path: { gamePath: legacyShortcut, savePaths: [], screenshotPath: '' },
    launcher: {
      mode: 'file',
      fileConfig: { path: legacyShortcut, args: [], monitorMode: 'process', monitorPath: 'VniteGameCache.Wrapper' },
      urlConfig: { url: '', browserPath: '', monitorMode: 'process', monitorPath: '' },
      scriptConfig: { workingDirectory: binV1, command: [], monitorMode: 'process', monitorPath: 'VniteGameCache.Wrapper' },
      useMagpie: false
    },
    utils: { markPath: 'D:\\Games\\G5', rootPath: 'D:\\Games\\G5' }
  }

  const firstMig = await migrateEntryTransaction({
    gameId: gRepair,
    displayName: 'Repair Game',
    localDoc: repairLocalDoc,
    sourceBinDir: binV1,
    wrappersRoot: repairWrappers,
    shortcutRoot: repairShortcuts,
    existingBackup: repairBackup,
    persistBackup: async (s) => { repairBackup = JSON.parse(JSON.stringify(s)) },
    writeGameLocal: async (_id, doc) => { repairLocalDoc = JSON.parse(JSON.stringify(doc)) },
    verifyGameLocal: async (_id, expected) => repairLocalDoc.launcher.fileConfig.monitorPath === expected.launcher.fileConfig.monitorPath,
    isGameRunning: async () => false
  })
  assert.strictEqual(firstMig.ok, true)
  assert.strictEqual(repairBackup.original_shortcut.TargetPath.toLowerCase(), legacyWrapperExe.toLowerCase())

  // Corrupt migrated .lnk (point to broken path) and delete per-game Wrapper.dll
  writeShortcut({
    shortcutPath: legacyShortcut,
    targetPath: path.join(root, 'non-existent.exe'),
    argumentsText: '--broken',
    workingDirectory: root,
    description: 'corrupted'
  })
  fs.rmSync(path.join(repairWrappers, gRepair, 'VniteGameCache.Wrapper.dll'), { force: true })

  // Repair by calling migrateEntryTransaction again while existingBackup.state === 'migrated'
  const repaired = await migrateEntryTransaction({
    gameId: gRepair,
    displayName: 'Repair Game',
    localDoc: repairLocalDoc,
    sourceBinDir: binV1,
    wrappersRoot: repairWrappers,
    shortcutRoot: repairShortcuts,
    existingBackup: repairBackup,
    persistBackup: async (s) => { repairBackup = JSON.parse(JSON.stringify(s)) },
    writeGameLocal: async (_id, doc) => { repairLocalDoc = JSON.parse(JSON.stringify(doc)) },
    verifyGameLocal: async (_id, expected) => repairLocalDoc.launcher.fileConfig.monitorPath === expected.launcher.fileConfig.monitorPath,
    isGameRunning: async () => false
  })
  assert.strictEqual(repaired.already_migrated, false)
  assert(fs.existsSync(path.join(repairWrappers, gRepair, 'VniteGameCache.Wrapper.dll')))
  const expectedPerGameExe = path.join(repairWrappers, gRepair, 'VniteGameCache.Wrapper.exe')
  assert.strictEqual(readShortcutInfo(legacyShortcut).TargetPath.toLowerCase(), expectedPerGameExe.toLowerCase())
  // Original rollback snapshot MUST still point to legacyWrapperExe (NOT per-game wrapper)!
  assert.strictEqual(repairBackup.original_shortcut.TargetPath.toLowerCase(), legacyWrapperExe.toLowerCase())
  assert.strictEqual(repairBackup.local_doc.launcher.fileConfig.monitorPath, 'VniteGameCache.Wrapper')

  // Rollback after repair must restore legacyWrapperExe & remove per-game dir
  const rolledAfterRepair = await rollbackEntryTransaction({
    gameId: gRepair,
    backup: repairBackup,
    writeGameLocal: async (_id, doc) => { repairLocalDoc = JSON.parse(JSON.stringify(doc)) },
    verifyGameLocal: async (_id, expected) => repairLocalDoc.launcher.fileConfig.monitorPath === expected.launcher.fileConfig.monitorPath,
    clearBackup: async () => { repairBackup = null },
    isGameRunning: async () => false
  })
  assert.strictEqual(rolledAfterRepair.removed_per_game_wrapper_dir, true)
  assert(!fs.existsSync(path.join(repairWrappers, gRepair)))
  const restoredInfo = readShortcutInfo(legacyShortcut)
  assert.strictEqual(restoredInfo.TargetPath.toLowerCase(), legacyWrapperExe.toLowerCase())
  assert(fs.existsSync(restoredInfo.TargetPath))
  assert.strictEqual(repairLocalDoc.launcher.fileConfig.monitorPath, 'VniteGameCache.Wrapper')

  // 11. Process query failure fails closed (state = 'unknown')
  for (const name of ['VniteGameCache.Wrapper.exe', 'dotnet.exe']) {
    const unreadable = probeWrapperProcessState({
      gameId: gRepair,
      wrapperExePath: expectedPerGameExe,
      queryProcesses: () => [{ Name: name, ProcessId: 17, ExecutablePath: null, CommandLine: null }]
    })
    assert.strictEqual(unreadable.state, 'unknown')
  }
  const unknownProbe = probeWrapperProcessState({
    gameId: gRepair,
    wrapperExePath: expectedPerGameExe,
    queryProcesses: () => { throw new Error('CIM/WMI unavailable') }
  })
  assert.strictEqual(unknownProbe.state, 'unknown')
  assert.strictEqual(unknownProbe.unknown, true)

  // Re-deploy repairWrappers briefly to verify upgrade/migrate/rollback fail closed on 'unknown'
  const mForUnknown = await migrateEntryTransaction({
    gameId: gRepair,
    displayName: 'Unknown Test',
    localDoc: repairLocalDoc,
    sourceBinDir: binV1,
    wrappersRoot: repairWrappers,
    shortcutRoot: repairShortcuts,
    existingBackup: null,
    persistBackup: async (s) => { repairBackup = JSON.parse(JSON.stringify(s)) },
    writeGameLocal: async (_id, doc) => { repairLocalDoc = JSON.parse(JSON.stringify(doc)) },
    isGameRunning: async () => false
  })
  assert.strictEqual(mForUnknown.ok, true)

  const deferredUnknown = await upgradePerGameWrapperSafe({
    gameId: gRepair,
    sourceBinDir: binV2,
    wrappersRoot: repairWrappers,
    isGameRunning: async () => { throw new Error('Probe crashed') }
  })
  assert.strictEqual(deferredUnknown.deferred, true)
  assert.strictEqual(deferredUnknown.reason, 'process_probe_failed')
  assert.strictEqual(fs.readFileSync(path.join(repairWrappers, gRepair, 'VniteGameCache.Wrapper.dll'), 'utf8'), 'VniteGameCache.Wrapper.dll:v1')

  await assert.rejects(() => rollbackEntryTransaction({
    gameId: gRepair,
    backup: repairBackup,
    writeGameLocal: async () => {},
    isGameRunning: async () => ({ state: 'unknown', unknown: true, reason: 'cim_timeout' })
  }), (err) => err.code === 'PROCESS_STATE_UNKNOWN')
  assert(fs.existsSync(path.join(repairWrappers, gRepair)))

  await assert.rejects(() => migrateEntryTransaction({
    gameId: '66666666-6666-4666-8666-666666666606',
    displayName: 'Unknown Migrate',
    localDoc: repairLocalDoc,
    sourceBinDir: binV1,
    wrappersRoot: repairWrappers,
    shortcutRoot: repairShortcuts,
    persistBackup: async () => { throw new Error('Should not persist backup when unknown') },
    writeGameLocal: async () => {},
    isGameRunning: async () => ({ state: 'unknown', unknown: true, reason: 'cim_timeout' })
  }), (err) => err.code === 'PROCESS_STATE_UNKNOWN')

  // 12. Detect running legacy shared Wrapper by --game-id
  const targetId = '77777777-7777-4777-8777-777777777707'
  const otherId = '88888888-8888-4888-8888-888888888808'
  assert.strictEqual(commandLineMatchesGameId(`"C:\\bin\\VniteGameCache.Wrapper.exe" --game-id=${targetId}`, targetId), true)
  assert.strictEqual(commandLineMatchesGameId(`"C:\\bin\\VniteGameCache.Wrapper.exe" --game-id "${targetId}"`, targetId), true)
  assert.strictEqual(commandLineMatchesGameId(`"C:\\bin\\VniteGameCache.Wrapper.exe" --game-id=${otherId}`, targetId), false)

  const sharedHit = probeWrapperProcessState({
    gameId: targetId,
    wrapperExePath: path.join(repairWrappers, targetId, 'VniteGameCache.Wrapper.exe'),
    queryProcesses: () => [{
      ProcessId: 12345,
      Name: 'VniteGameCache.Wrapper.exe',
      ExecutablePath: legacyWrapperExe,
      CommandLine: `"${legacyWrapperExe}" --game-id=${targetId}`
    }]
  })
  assert.strictEqual(sharedHit.state, 'running')
  assert.deepStrictEqual(sharedHit.matched_pids, [12345])

  const otherOnly = probeWrapperProcessState({
    gameId: targetId,
    wrapperExePath: path.join(repairWrappers, targetId, 'VniteGameCache.Wrapper.exe'),
    queryProcesses: () => [{
      ProcessId: 99999,
      Name: 'VniteGameCache.Wrapper.exe',
      ExecutablePath: legacyWrapperExe,
      CommandLine: `"${legacyWrapperExe}" --game-id=${otherId}`
    }]
  })
  assert.strictEqual(otherOnly.state, 'stopped')

  const { cachePreparationCover } = require('../src/VniteGameCache.Plugin/index.js').__test
  const previousDataRoot = process.env.VGC_DATA_ROOT
  const coverRoot = path.join(repairWrappers, 'cover-fixture')
  process.env.VGC_DATA_ROOT = coverRoot
  try {
    const original = new Uint8Array([1, 2, 3])
    let reads = 0
    const api = { GameDB: {
      getGameLocal: async () => ({ launcher: { mode: 'file', fileConfig: { monitorPath: 'VniteGameCache.Wrapper' } } }),
      getGameImage: async (id, type) => {
        assert.strictEqual(id, targetId)
        assert.strictEqual(type, 'cover')
        reads++
        return original
      }
    } }
    await cachePreparationCover(api, targetId, async input => {
      assert.deepStrictEqual(input, Buffer.from(original))
      return Buffer.from('preview')
    })
    await cachePreparationCover(api, targetId, async () => { throw new Error('Unexpected re-encoding') })
    assert.strictEqual(reads, 1)
    assert.strictEqual(fs.readFileSync(path.join(coverRoot, 'preparation-covers', targetId + '.png'), 'utf8'), 'preview')
  } finally {
    if (previousDataRoot === undefined) delete process.env.VGC_DATA_ROOT
    else process.env.VGC_DATA_ROOT = previousDataRoot
  }

  await assert.rejects(() => migrateEntryTransaction({
    gameId: targetId,
    displayName: 'Shared Running',
    localDoc: repairLocalDoc,
    sourceBinDir: binV1,
    wrappersRoot: repairWrappers,
    shortcutRoot: repairShortcuts,
    persistBackup: async () => {},
    writeGameLocal: async () => {},
    isGameRunning: async (id, exe) => probeWrapperProcessState({
      gameId: id,
      wrapperExePath: exe,
      queryProcesses: () => [{
        ProcessId: 12345,
        Name: 'VniteGameCache.Wrapper.exe',
        ExecutablePath: legacyWrapperExe,
        CommandLine: `"${legacyWrapperExe}" --game-id=${targetId}`
      }]
    })
  }), (err) => err.code === 'GAME_RUNNING')
}
