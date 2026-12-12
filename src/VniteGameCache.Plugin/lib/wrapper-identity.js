const { normalizeGuid, getPerGameWrapperPaths } = require('../per-game-wrapper-migration.js')
const path = require('path')

const { getLocalAppDataRoot } = require('./paths')
const { pathEquals } = require('./routes')

function perGameWrapperBackupKey(gameId) {
  return `perGameWrapperBackup:${normalizeGuid(gameId)}`
}

function perGameWrapperPendingUpgradeKey(gameId) {
  return `perGameWrapperPendingUpgrade:${normalizeGuid(gameId)}`
}

function getPerGameWrappersRoot(overrideRoot = '') {
  const configured = String(overrideRoot || '').trim()
  if (configured) return path.resolve(configured)
  return path.join(getLocalAppDataRoot(), 'wrappers')
}

function isPerGameWrapperManagedLocalDoc(local, gameId, wrappersRoot = getPerGameWrappersRoot()) {
  if (!local?.launcher || local.launcher.mode !== 'file') return false
  if (local.launcher.fileConfig?.monitorMode !== 'file') return false
  try {
    const paths = getPerGameWrapperPaths(wrappersRoot, gameId)
    return pathEquals(local.launcher.fileConfig?.monitorPath, paths.wrapperExePath) ||
      pathEquals(local.launcher.fileConfig?.monitorPath, require('./shared-runtime').thinPath(gameId))
  } catch {
    return false
  }
}

function requireSingleExplicitGameId(payload) {
  if (!payload || typeof payload !== 'object' || Array.isArray(payload.game_ids) || Array.isArray(payload.selected_game_ids)) {
    throw new Error('Explicit single game_id is required; bulk migration is not supported on this endpoint')
  }
  const raw = payload.game_id
  if (!raw || typeof raw !== 'string' || raw.trim() === '*') {
    throw new Error('Explicit single canonical GUID game_id is required')
  }
  return normalizeGuid(raw)
}

function extractEventGameId(args) {
  for (const arg of args) {
    if (arg && typeof arg === 'object' && typeof arg.gameId === 'string' && arg.gameId.trim()) {
      return arg.gameId.trim()
    }
    if (arg && typeof arg === 'object' && typeof arg.game_id === 'string' && arg.game_id.trim()) {
      return arg.game_id.trim()
    }
  }
  return ''
}

module.exports = {
  isPerGameWrapperManagedLocalDoc,
  getPerGameWrappersRoot,
  extractEventGameId,
  perGameWrapperPendingUpgradeKey,
  perGameWrapperBackupKey,
  requireSingleExplicitGameId
}
