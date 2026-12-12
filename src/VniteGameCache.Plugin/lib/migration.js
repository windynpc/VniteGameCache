const { thinPath, readBuild, publishRuntime, removeThin } = require('./shared-runtime')
const crypto = require('crypto')
const {
  collectSameBuildRuntimeFiles,
  getPerGameWrapperPaths,
  migrateEntryTransaction,
  upgradePerGameWrapperSafe,
  rollbackEntryTransaction
} = require('../per-game-wrapper-migration.js')
const fs = require('fs')
const path = require('path')
const pluginState = require('./state')

const {
  requireSingleExplicitGameId,
  getPerGameWrappersRoot,
  perGameWrapperBackupKey,
  perGameWrapperPendingUpgradeKey,
  isPerGameWrapperManagedLocalDoc
} = require('./wrapper-identity')
const { safeGetGameLocal } = require('./game-documents')
const {
  isSingleGameRunning,
  resolvePerGameSourceBinDir,
  addPendingUpgradeIndex,
  removePendingUpgradeIndex
} = require('./upgrades')
const { getLocalAppDataRoot } = require('./paths')
const { writeFullGameLocal, isGameLocalWriteVerified } = require('./game-writes')
const { log } = require('./logs')

async function getPerGameWrapperStatus(payload = {}) {
  if (!pluginState.apiRef?.PluginDB || !pluginState.apiRef?.GameDB) {
    throw new Error('PluginDB and GameDB are required')
  }
  const canonicalId = requireSingleExplicitGameId(payload)
  const wrappersRoot = getPerGameWrappersRoot(payload.wrappers_root)
  const paths = getPerGameWrapperPaths(wrappersRoot, canonicalId)
  const local = await safeGetGameLocal(pluginState.apiRef.GameDB, canonicalId)
  const backup = await pluginState.apiRef.PluginDB.getValue(perGameWrapperBackupKey(canonicalId), null)
  const pendingUpgrade = await pluginState.apiRef.PluginDB.getValue(perGameWrapperPendingUpgradeKey(canonicalId), null)
  const thin = backup?.route === 'v2'
  const exe = thin ? thinPath(canonicalId) : paths.wrapperExePath
  const manifestExists = !thin && fs.existsSync(paths.manifestPath)
  const manifest = manifestExists ? JSON.parse(fs.readFileSync(paths.manifestPath, 'utf8')) : null
  const processCheck = await isSingleGameRunning(canonicalId, exe)
  return {
    ok: true,
    game_id: canonicalId,
    state: backup?.state || (isPerGameWrapperManagedLocalDoc(local, canonicalId, wrappersRoot) ? 'migrated' : 'legacy'),
    is_per_game_managed: isPerGameWrapperManagedLocalDoc(local, canonicalId, wrappersRoot),
    running: processCheck.state === 'unknown' ? null : processCheck.running,
    process_state: processCheck.state,
    pending_upgrade: pendingUpgrade,
    route: backup ? (backup.route || 'v1') : 'legacy',
    wrapper_exe_path: exe,
    manifest_exists: manifestExists,
    wrapper_dll_sha256: manifest?.wrapper_dll_sha256 || null,
    build_fingerprint: thin ? readBuild() : manifest?.build_fingerprint || null,
    has_backup: Boolean(backup?.local_doc)
  }
}

async function migrateSingleEntryToPerGameWrapper(payload = {}) {
  if (!pluginState.apiRef?.PluginDB || !pluginState.apiRef?.GameDB) {
    throw new Error('PluginDB and GameDB are required')
  }
  const canonicalId = requireSingleExplicitGameId(payload)
  const gameDb = pluginState.apiRef.GameDB
  const gameDoc = typeof gameDb.getGame === 'function'
    ? await gameDb.getGame(canonicalId)
    : (await gameDb.getAllGames())?.[canonicalId]
  const localDoc = await safeGetGameLocal(gameDb, canonicalId)
  if (!localDoc) {
    throw new Error(`Game local document not found for ${canonicalId}`)
  }

  const sourceBinDir = await resolvePerGameSourceBinDir(payload)
  const wrappersRoot = getPerGameWrappersRoot(payload.wrappers_root)
  const shortcutRoot =
    String(payload.shortcut_root || '').trim() ||
    (await pluginState.apiRef.PluginDB.getValue('launcherShortcutRoot', '')) ||
    path.join(getLocalAppDataRoot(), 'launchers')
  const existingBackup = await pluginState.apiRef.PluginDB.getValue(perGameWrapperBackupKey(canonicalId), null)

  const route = payload.route ?? existingBackup?.route ?? 'v1'
  if (route === 'v2' && payload.extra_wrapper_args) throw Error('Thin launcher accepts only the directory game ID')
  const firstKey = 'firstWrapperRoute:' + canonicalId
  const first = await pluginState.apiRef.PluginDB.getValue(firstKey, null)
  const result = await migrateEntryTransaction({
    route,
    gameId: canonicalId,
    displayName: payload.display_name || gameDoc?.metadata?.name || canonicalId,
    localDoc,
    sourceBinDir,
    wrappersRoot,
    shortcutRoot,
    extraWrapperArgs: String(payload.extra_wrapper_args || '').trim(),
    existingBackup: existingBackup || first,
    persistBackup: async (snapshot) => {
      if (!first && snapshot.state === 'migrating') {
        await pluginState.apiRef.PluginDB.setValue(firstKey, snapshot)
      }
      await pluginState.apiRef.PluginDB.setValue(perGameWrapperBackupKey(canonicalId), snapshot)
    },
    writeGameLocal: async (id, nextLocal) => {
      await writeFullGameLocal(gameDb, id, nextLocal)
    },
    verifyGameLocal: async (id, expectedLocal) => {
      if (typeof gameDb.getGameLocal !== 'function') return true
      const readback = await safeGetGameLocal(gameDb, id)
      return isGameLocalWriteVerified(readback, expectedLocal)
    },
    isGameRunning: isSingleGameRunning
  })
  if (route === 'v2') {
    await pluginState.apiRef.PluginDB.setValue(perGameWrapperPendingUpgradeKey(canonicalId), null)
    await removePendingUpgradeIndex(canonicalId)
  }
  if (existingBackup?.state === 'migrated' && route !== (existingBackup.route || 'v1')) {
    try {
      result.retired = route === 'v2'
        ? retireVerifiedCopy(getPerGameWrapperPaths(wrappersRoot, canonicalId))
        : removeThin(canonicalId, existingBackup.per_game_wrapper_exe, existingBackup.launcher_sha256)
    } catch { result.retired = false }
  }
  return result
}

// A modified or unrecognized v1 directory is left untouched.
function retireVerifiedCopy(paths) {
  const { wrapperDir, manifestPath, canonicalId } = paths
  if (!fs.existsSync(manifestPath) || fs.lstatSync(wrapperDir).isSymbolicLink()) return false
  const manifest = JSON.parse(fs.readFileSync(manifestPath, 'utf8'))
  if (manifest.game_id !== canonicalId) return false
  const files = fs.readdirSync(wrapperDir, { recursive: true, withFileTypes: true })
  if (files.some(f => f.isSymbolicLink())) return false
  const actual = files.filter(f => f.isFile()).map(f => path.join(f.parentPath || f.path, f.name))
  if (actual.length !== manifest.files.length + 1) return false
  for (const file of actual) {
    if (file === manifestPath) continue
    const rel = path.relative(wrapperDir, file).split(path.sep).join('/')
    const expected = manifest.files.find(f => f.relative_path === rel)
    if (!expected || expected.sha256 !== crypto.createHash('sha256').update(fs.readFileSync(file)).digest('hex')) return false
  }
  for (const file of actual) fs.unlinkSync(file)
  for (const dir of files.filter(f => f.isDirectory()).reverse()) fs.rmdirSync(path.join(dir.parentPath || dir.path, dir.name))
  fs.rmdirSync(wrapperDir)
  return true
}

async function upgradeSharedRuntime(payload = {}) {
  if (payload.scope !== 'shared') throw Error('Explicit shared runtime scope required')
  const source = await resolvePerGameSourceBinDir(payload)
  const release = publishRuntime(source, collectSameBuildRuntimeFiles(source))
  return { ok: true, scope: 'shared', ...release }
}

async function upgradeSingleEntryPerGameWrapper(payload = {}) {
  if (!pluginState.apiRef?.PluginDB) {
    throw new Error('PluginDB is required')
  }
  const canonicalId = requireSingleExplicitGameId(payload)
  const wrappersRoot = getPerGameWrappersRoot(payload.wrappers_root)
  const sourceBinDir = await resolvePerGameSourceBinDir(payload)
  const active = await pluginState.apiRef.PluginDB.getValue(perGameWrapperBackupKey(canonicalId), null)
  if (active?.route === 'v2') throw Error('Use upgrade-runtime with explicit shared scope for v2')
  const result = await upgradePerGameWrapperSafe({
    gameId: canonicalId,
    sourceBinDir,
    wrappersRoot,
    isGameRunning: isSingleGameRunning
  })

  if (result.deferred) {
    await pluginState.apiRef.PluginDB.setValue(perGameWrapperPendingUpgradeKey(canonicalId), {
      game_id: canonicalId,
      source_bin_dir: sourceBinDir,
      wrappers_root: wrappersRoot,
      reason: result.reason,
      requested_utc: new Date().toISOString()
    })
    await addPendingUpgradeIndex(canonicalId)
    await log('per_game_wrapper_upgrade_deferred', {
      game_id: canonicalId,
      reason: result.reason
    })
    return result
  }

  await pluginState.apiRef.PluginDB.setValue(perGameWrapperPendingUpgradeKey(canonicalId), null)
  await removePendingUpgradeIndex(canonicalId)
  const backup = await pluginState.apiRef.PluginDB.getValue(perGameWrapperBackupKey(canonicalId), null)
  if (backup) {
    await pluginState.apiRef.PluginDB.setValue(perGameWrapperBackupKey(canonicalId), {
      ...backup,
      state: 'migrated',
      upgraded_utc: new Date().toISOString(),
      build_fingerprint: result.after_fingerprint || backup.build_fingerprint,
      wrapper_dll_sha256: result.after_dll_sha256 || backup.wrapper_dll_sha256
    })
  }
  return result
}

async function rollbackSingleEntryFromPerGameWrapper(payload = {}) {
  if (!pluginState.apiRef?.PluginDB || !pluginState.apiRef?.GameDB) {
    throw new Error('PluginDB and GameDB are required')
  }
  const canonicalId = requireSingleExplicitGameId(payload)
  const gameDb = pluginState.apiRef.GameDB
  const backup = await pluginState.apiRef.PluginDB.getValue(perGameWrapperBackupKey(canonicalId), null)
  if (!backup) {
    throw new Error(`No per-game Wrapper rollback snapshot found for ${canonicalId}`)
  }

  const firstKey = 'firstWrapperRoute:' + canonicalId
  if (!await pluginState.apiRef.PluginDB.getValue(firstKey, null)) {
    await pluginState.apiRef.PluginDB.setValue(firstKey, { ...backup, state: 'original' })
  }
  const current = await safeGetGameLocal(gameDb, canonicalId)
  if (!current) throw Error('Missing current game local document')
  const original = backup.local_doc
  const restored = structuredClone(current)
  restored.path.gamePath = original.path.gamePath
  restored.launcher.mode = original.launcher.mode
  for (const [section, keys] of [['fileConfig', ['path', 'args', 'monitorMode', 'monitorPath']],
    ['scriptConfig', ['workingDirectory', 'command', 'monitorMode', 'monitorPath']]]) {
    for (const key of keys) restored.launcher[section][key] = original.launcher[section]?.[key]
  }
  const result = await rollbackEntryTransaction({
    gameId: canonicalId,
    backup: { ...backup, local_doc: restored },
    writeGameLocal: async (id, restoredLocal) => {
      await writeFullGameLocal(gameDb, id, restoredLocal)
    },
    verifyGameLocal: async (id, expectedLocal) => {
      if (typeof gameDb.getGameLocal !== 'function') return true
      const readback = await safeGetGameLocal(gameDb, id)
      return isGameLocalWriteVerified(readback, expectedLocal)
    },
    clearBackup: async (id) => {
      await pluginState.apiRef.PluginDB.setValue(perGameWrapperBackupKey(id), null)
      await pluginState.apiRef.PluginDB.setValue(perGameWrapperPendingUpgradeKey(id), null)
      await removePendingUpgradeIndex(id)
    },
    isGameRunning: isSingleGameRunning,
    removePerGameWrapperDir: payload.remove_per_game_wrapper_dir !== false
  })

  return result
}

const { guardRouteWrite } = require('./route-guard')
module.exports = {
  upgradeSharedRuntime: guardRouteWrite(upgradeSharedRuntime),
  getPerGameWrapperStatus,
  migrateSingleEntryToPerGameWrapper: guardRouteWrite(migrateSingleEntryToPerGameWrapper),
  upgradeSingleEntryPerGameWrapper,
  rollbackSingleEntryFromPerGameWrapper: guardRouteWrite(rollbackSingleEntryFromPerGameWrapper)
}
