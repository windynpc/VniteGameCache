const { createRequire } = require('module')
const path = require('path')
const fs = require('fs')
const crypto = require('crypto')
const { normalizeGuid, getPerGameWrapperPaths } = require('../per-game-wrapper-migration.js')

const { safeGetGameLocal } = require('./game-documents')
const { getLocalAppDataRoot, writeCommandResult } = require('./paths')
const { log } = require('./logs')
const {
  activeRunningGameIds,
  pendingRuntimeRecovery,
  deferredUpgradeTimers,
  lifecycleSubscriptions
} = require('./state')
const { extractEventGameId, getPerGameWrappersRoot } = require('./wrapper-identity')
const { scheduleDeferredUpgradeForGame, isSingleGameRunning } = require('./upgrades')
const { buildPhase6Args, runAgentJson } = require('./agent')

const { getWrapperProcessName, isWrapperShortcutPathForGame } = require('./routes')
const { isPerGameWrapperManagedLocalDoc } = require('./wrapper-identity')

async function hasManagedRoute(api, gameId, local) {
  const config = local?.launcher?.[local.launcher.mode + 'Config']
  if (!config || !normalizeGuid(gameId)) return false
  if (isPerGameWrapperManagedLocalDoc(local, gameId)) return true
  if (isWrapperShortcutPathForGame(config.path, gameId)) return true
  const configured = await api.PluginDB?.getValue?.('wrapperLauncherPath', '')
  const name = getWrapperProcessName(configured || process.env.VGC_WRAPPER_PATH || '')
  return String(config.monitorPath || '').replace(/\.exe$/i, '').toLowerCase() === name.toLowerCase()
}

async function resizePreparationCover(original) {
  const { app } = require('electron')
  const appRequire = createRequire(path.join(app.getAppPath(), 'package.json'))
  const sharp = appRequire('sharp')
  const png = await sharp(original, { limitInputPixels: 16 * 1024 * 1024 })
    .resize(144, 192, { fit: 'inside', withoutEnlargement: true })
    .png({ compressionLevel: 9, palette: true })
    .toBuffer()
  if (png.length <= 256 * 1024) return png
  return sharp(original, { limitInputPixels: 16 * 1024 * 1024 })
    .resize(96, 128, { fit: 'inside', withoutEnlargement: true })
    .png({ compressionLevel: 9, palette: true })
    .toBuffer()
}

async function cachePreparationCover(api, gameId, resize = resizePreparationCover) {
  if (typeof api.GameDB?.getGameImage !== 'function') return
  const local = await safeGetGameLocal(api.GameDB, gameId)
  if (!await hasManagedRoute(api, gameId, local)) return
  const root = path.join(getLocalAppDataRoot(), 'preparation-covers')
  const target = path.join(root, gameId + '.png')
  if (fs.existsSync(target)) return
  const original = await api.GameDB.getGameImage(gameId, 'cover')
  if (!(original instanceof Uint8Array) || original.byteLength === 0 || original.byteLength > 4 * 1024 * 1024) return
  const data = await resize(Buffer.from(original))
  if (data.length > 256 * 1024) return
  fs.mkdirSync(root, { recursive: true })
  if (fs.lstatSync(root).isSymbolicLink()) return
  const temp = target + '.' + crypto.randomUUID() + '.tmp'
  try {
    fs.writeFileSync(temp, data, { flag: 'wx' })
    fs.renameSync(temp, target)
    await log('preparation_cover_cached', { game_id: gameId })
  } finally {
    fs.rmSync(temp, { force: true })
  }
}

async function recordNativeSaveCoverage(api, gameId, final) {
  const capturedUtc = new Date().toISOString()
  const local = await safeGetGameLocal(api.GameDB, gameId)
  if (!await hasManagedRoute(api, gameId, local)) return
  if (activeRunningGameIds.has(gameId) === final) return
  const nativePaths = local?.path?.savePaths
  const fullyQualified = value => typeof value === 'string' && /^(?:[a-z]:[\\/]|\\\\)/i.test(value)
  const paths = Array.isArray(nativePaths) && nativePaths.length <= 32 && nativePaths.every(fullyQualified)
    ? nativePaths : null
  const root = path.join(getLocalAppDataRoot(), 'save-radar')
  fs.mkdirSync(root, { recursive: true })
  if (fs.lstatSync(root).isSymbolicLink()) return
  writeCommandResult(path.join(root, gameId + '.coverage.json'), { captured_utc: capturedUtc, paths, final })
}

function registerPerGameWrapperLifecycleListeners(api) {
  const eventBus = api?.eventBus
  if (!eventBus || typeof eventBus.on !== 'function') return

  const onGameLaunched = (...args) => {
    const rawId = extractEventGameId(args)
    if (!rawId) return
    try {
      const canonicalId = normalizeGuid(rawId)
      activeRunningGameIds.add(canonicalId)
      void recordNativeSaveCoverage(api, canonicalId, false).catch(() => {})
      void cachePreparationCover(api, canonicalId).catch(() =>
        log('preparation_cover_unavailable', { game_id: canonicalId }))
      clearTimeout(pendingRuntimeRecovery.get(canonicalId)?.timer)
      pendingRuntimeRecovery.delete(canonicalId)
      const pendingTimer = deferredUpgradeTimers.get(canonicalId)
      if (pendingTimer) {
        clearTimeout(pendingTimer)
        deferredUpgradeTimers.delete(canonicalId)
      }
    } catch { /* Ignore non-GUID IDs from unrelated plugins. */ }
  }

  const onGameStopped = (...args) => {
    const rawId = extractEventGameId(args)
    if (!rawId) return
    try {
      const canonicalId = normalizeGuid(rawId)
      activeRunningGameIds.delete(canonicalId)
      void recordNativeSaveCoverage(api, canonicalId, true).catch(() => {})
      scheduleDeferredUpgradeForGame(canonicalId)
      scheduleRuntimeRecovery(canonicalId)
    } catch { /* Ignore non-GUID IDs. */ }
  }

  eventBus.on('game:launched', onGameLaunched)
  eventBus.on('game:stopped', onGameStopped)
  lifecycleSubscriptions.push(['game:launched', onGameLaunched])
  lifecycleSubscriptions.push(['game:stopped', onGameStopped])
}

async function listRuntimeSessions(gameId) {
  const args = await buildPhase6Args('runtime-sessions', { game_id: gameId })
  const response = await runAgentJson('runtime-sessions', args)
  if (response.exit_code !== 0 || !Array.isArray(response.result)) {
    throw new Error('Agent could not list tracked Wrapper sessions')
  }
  return response.result
}

async function recoverStoppedRuntimeSession(session, isCurrent, probe, recover) {
  if (!isCurrent() || await probe(session.game_id) !== 'stopped' || !isCurrent()) return false
  await recover(session)
  return true
}

function scheduleRuntimeRecovery(gameId, capturedSessions) {
  if (activeRunningGameIds.has(gameId) || pendingRuntimeRecovery.has(gameId)) return
  const ticket = {}
  pendingRuntimeRecovery.set(gameId, ticket)
  const isCurrent = () => pendingRuntimeRecovery.get(gameId) === ticket && !activeRunningGameIds.has(gameId)
  // Capture the session before waiting. Agent compares the same token at write time.
  const initial = capturedSessions ? Promise.resolve(capturedSessions) : listRuntimeSessions(gameId)
  initial.then((sessions) => {
    if (!isCurrent()) return
    ticket.timer = setTimeout(async () => {
      try {
        for (const session of sessions) {
          await recoverStoppedRuntimeSession(session, isCurrent, async (id) => {
            const paths = getPerGameWrapperPaths(getPerGameWrappersRoot(), id)
            return (await isSingleGameRunning(id, paths.wrapperExePath)).state
          }, async (candidate) => {
            const args = await buildPhase6Args('runtime-recover', { game_id: candidate.game_id })
            if (!isCurrent()) return
            const receipt = await runAgentJson('runtime-recover', [...args, '--session-id', candidate.session_id])
            if (receipt.exit_code !== 0) throw new Error('Agent runtime recovery failed')
            await log('runtime_recovery_result', { game_id: candidate.game_id, status: receipt.result?.status })
          })
        }
      } catch (error) {
        await log('runtime_recovery_failed', { game_id: gameId, error: error.message })
      } finally {
        if (pendingRuntimeRecovery.get(gameId) === ticket) pendingRuntimeRecovery.delete(gameId)
      }
    }, 1500)
  }).catch(async (error) => {
    if (pendingRuntimeRecovery.get(gameId) === ticket) pendingRuntimeRecovery.delete(gameId)
    await log('runtime_recovery_snapshot_failed', { game_id: gameId, error: error.message })
  })
}

function unregisterPerGameWrapperLifecycleListeners(api) {
  const eventBus = api?.eventBus
  while (lifecycleSubscriptions.length > 0) {
    const [eventName, handler] = lifecycleSubscriptions.pop()
    try {
      if (eventBus && typeof eventBus.off === 'function') {
        eventBus.off(eventName, handler)
      } else if (eventBus && typeof eventBus.removeListener === 'function') {
        eventBus.removeListener(eventName, handler)
      }
    } catch { /* Ignore cleanup errors during deactivate. */ }
  }
}

module.exports = {
  registerPerGameWrapperLifecycleListeners,
  listRuntimeSessions,
  scheduleRuntimeRecovery,
  unregisterPerGameWrapperLifecycleListeners,
  cachePreparationCover,
  recoverStoppedRuntimeSession
}
