const {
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
  const manifestExists = fs.existsSync(paths.manifestPath)
  const manifest = manifestExists ? JSON.parse(fs.readFileSync(paths.manifestPath, 'utf8')) : null
  const processCheck = await isSingleGameRunning(canonicalId, paths.wrapperExePath)
  return {
    ok: true,
    game_id: canonicalId,
    state: backup?.state || (isPerGameWrapperManagedLocalDoc(local, canonicalId, wrappersRoot) ? 'migrated' : 'legacy'),
    is_per_game_managed: isPerGameWrapperManagedLocalDoc(local, canonicalId, wrappersRoot),
    running: processCheck.state === 'unknown' ? null : processCheck.running,
    process_state: processCheck.state,
    pending_upgrade: pendingUpgrade,
    wrapper_exe_path: paths.wrapperExePath,
    manifest_exists: manifestExists,
    wrapper_dll_sha256: manifest?.wrapper_dll_sha256 || null,
    build_fingerprint: manifest?.build_fingerprint || null,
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

  return await migrateEntryTransaction({
    gameId: canonicalId,
    displayName: payload.display_name || gameDoc?.metadata?.name || canonicalId,
    localDoc,
    sourceBinDir,
    wrappersRoot,
    shortcutRoot,
    extraWrapperArgs: String(payload.extra_wrapper_args || '').trim(),
    existingBackup,
    persistBackup: async (snapshot) => {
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
}

async function upgradeSingleEntryPerGameWrapper(payload = {}) {
  if (!pluginState.apiRef?.PluginDB) {
    throw new Error('PluginDB is required')
  }
  const canonicalId = requireSingleExplicitGameId(payload)
  const wrappersRoot = getPerGameWrappersRoot(payload.wrappers_root)
  const sourceBinDir = await resolvePerGameSourceBinDir(payload)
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

  const result = await rollbackEntryTransaction({
    gameId: canonicalId,
    backup,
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
  getPerGameWrapperStatus,
  migrateSingleEntryToPerGameWrapper: guardRouteWrite(migrateSingleEntryToPerGameWrapper),
  upgradeSingleEntryPerGameWrapper,
  rollbackSingleEntryFromPerGameWrapper: guardRouteWrite(rollbackSingleEntryFromPerGameWrapper)
}
