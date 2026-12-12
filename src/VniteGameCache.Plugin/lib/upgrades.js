const path = require('path')
const { probeWrapperProcessState, normalizeGuid, upgradePerGameWrapperSafe } = require('../per-game-wrapper-migration.js')
const pluginState = require('./state')

const {
  DEFAULT_DEFERRED_UPGRADE_DELAY_MS,
  deferredUpgradeTimers,
  activeRunningGameIds
} = require('./state')
const { log } = require('./logs')
const { getWrapperLauncherPath } = require('./takeover-evidence')
const {
  perGameWrapperPendingUpgradeKey,
  getPerGameWrappersRoot,
  perGameWrapperBackupKey
} = require('./wrapper-identity')

function scheduleDeferredUpgradeForGame(canonicalId, delayMs = DEFAULT_DEFERRED_UPGRADE_DELAY_MS) {
  if (!pluginState.apiRef?.PluginDB) return
  if (deferredUpgradeTimers.has(canonicalId)) {
    clearTimeout(deferredUpgradeTimers.get(canonicalId))
  }
  const timer = setTimeout(() => {
    deferredUpgradeTimers.delete(canonicalId)
    applyPendingPerGameWrapperUpgrade(canonicalId).catch(async (error) => {
      await log('per_game_wrapper_deferred_upgrade_failed', { game_id: canonicalId, error: error.message })
    })
  }, Math.max(0, Number(delayMs) || 0))
  deferredUpgradeTimers.set(canonicalId, timer)
}

async function addPendingUpgradeIndex(canonicalId) {
  const index = (await pluginState.apiRef.PluginDB.getValue('perGameWrapperPendingUpgradeIndex', [])) || []
  if (!index.includes(canonicalId)) {
    await pluginState.apiRef.PluginDB.setValue('perGameWrapperPendingUpgradeIndex', [...index, canonicalId])
  }
}

async function removePendingUpgradeIndex(canonicalId) {
  const index = (await pluginState.apiRef.PluginDB.getValue('perGameWrapperPendingUpgradeIndex', [])) || []
  if (index.includes(canonicalId)) {
    await pluginState.apiRef.PluginDB.setValue(
      'perGameWrapperPendingUpgradeIndex',
      index.filter((id) => id !== canonicalId)
    )
  }
}

async function resolvePerGameSourceBinDir(payload = {}) {
  const explicit = String(payload.source_bin_dir || '').trim()
  if (explicit) return path.resolve(explicit)
  const wrapperPath = await getWrapperLauncherPath()
  return path.dirname(wrapperPath)
}

async function isSingleGameRunning(canonicalId, wrapperExePath) {
  if (activeRunningGameIds.has(canonicalId)) {
    return { state: 'running', running: true, unknown: false, reason: 'event_active' }
  }
  return probeWrapperProcessState({ gameId: canonicalId, wrapperExePath })
}

async function applyPendingPerGameWrapperUpgrade(gameId) {
  if (!pluginState.apiRef?.PluginDB) return { ok: false, skipped: true, reason: 'plugin_not_activated' }
  const canonicalId = normalizeGuid(gameId)
  const pending = await pluginState.apiRef.PluginDB.getValue(perGameWrapperPendingUpgradeKey(canonicalId), null)
  if (!pending) return { ok: true, skipped: true, reason: 'no_pending_upgrade', game_id: canonicalId }

  const current = await pluginState.apiRef.PluginDB.getValue(perGameWrapperBackupKey(canonicalId), null)
  if (current?.route === 'v2') return { ok: true, skipped: true, reason: 'shared_runtime' }
  const wrappersRoot = getPerGameWrappersRoot(pending.wrappers_root)
  const sourceBinDir = pending.source_bin_dir || (await resolvePerGameSourceBinDir({}))
  const result = await upgradePerGameWrapperSafe({
    gameId: canonicalId,
    sourceBinDir,
    wrappersRoot,
    isGameRunning: isSingleGameRunning
  })

  if (result.deferred) {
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
  await log('per_game_wrapper_deferred_upgrade_applied', {
    game_id: canonicalId,
    upgraded: result.upgraded,
    after_dll_sha256: result.after_dll_sha256 || ''
  })
  return result
}

async function processPendingPerGameWrapperUpgrades() {
  if (!pluginState.apiRef?.PluginDB) return []
  const index = (await pluginState.apiRef.PluginDB.getValue('perGameWrapperPendingUpgradeIndex', [])) || []
  const results = []
  for (const id of index) {
    try {
      results.push(await applyPendingPerGameWrapperUpgrade(id))
    } catch (error) {
      results.push({ ok: false, game_id: id, error: error.message })
    }
  }
  return results
}

module.exports = {
  processPendingPerGameWrapperUpgrades,
  scheduleDeferredUpgradeForGame,
  isSingleGameRunning,
  resolvePerGameSourceBinDir,
  addPendingUpgradeIndex,
  removePendingUpgradeIndex,
  applyPendingPerGameWrapperUpgrade
}
