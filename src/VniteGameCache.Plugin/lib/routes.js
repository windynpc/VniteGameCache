const path = require('path')
const pluginState = require('./state')

const { buildWrapperCommand } = require('./shortcuts')

function classifyLaunchRoute(local, wrapperPath, gameId) {
  if (!local?.launcher) return 'Broken'
  const filePath = local.launcher.fileConfig?.path || ''
  const command = local.launcher.scriptConfig?.command || []
  const wrapperCommand = buildWrapperCommand(wrapperPath, gameId)
  if (
    local.launcher.mode === 'file' &&
    isWrapperShortcutPathForGame(filePath, gameId)
  ) {
    return 'WrapperManaged'
  }
  if (
    local.launcher.mode === 'script' &&
    Array.isArray(command) &&
    command.includes(wrapperCommand)
  ) {
    return 'WrapperManaged'
  }
  if (filePath && !pathEquals(filePath, wrapperPath)) return 'DirectSource'
  return 'Broken'
}

function isWrapperShortcutPathForGame(shortcutPath, gameId) {
  const value = String(shortcutPath || '').toLowerCase()
  const expected = String(gameId || '').toLowerCase()
  if (!value.endsWith('.lnk') || !expected) return false
  return value.endsWith(`${expected}.lnk`) || value.includes(expected)
}

function getGameProcessName(game) {
  const executablePath = game?.executable_path || ''
  if (!executablePath) return ''
  return path.basename(executablePath, path.extname(executablePath))
}

function getWrapperProcessName(wrapperPath) {
  const fileName = path.basename(wrapperPath, path.extname(wrapperPath))
  return fileName || 'VniteGameCache.Wrapper'
}

function getLauncherMonitorPath(local) {
  if (!local?.launcher) return ''
  if (local.launcher.mode === 'script') {
    return local.launcher.scriptConfig?.monitorPath || ''
  }
  if (local.launcher.mode === 'file') {
    return local.launcher.fileConfig?.monitorPath || ''
  }
  return local.launcher.scriptConfig?.monitorPath || local.launcher.fileConfig?.monitorPath || ''
}

async function backupOriginalLaunchFields(gameId, localDoc, reason) {
  const key = launchBackupKey(gameId)
  const existing = await pluginState.apiRef.PluginDB.getValue(key, null)
  if (existing?.local_doc) return
  await pluginState.apiRef.PluginDB.setValue(key, {
    game_id: gameId,
    reason,
    launch_entry_version: 1,
    local_doc: localDoc,
    original_executable_path: localDoc?.launcher?.fileConfig?.path || localDoc?.path?.gamePath || '',
    original_arguments: localDoc?.launcher?.fileConfig?.args || [],
    original_working_directory: localDoc?.launcher?.scriptConfig?.workingDirectory || '',
    backed_up_utc: new Date().toISOString()
  })
}

function launchBackupKey(gameId) {
  return `launchBackup:${gameId}`
}

function pathEquals(left, right) {
  return String(left || '').toLowerCase() === String(right || '').toLowerCase()
}

module.exports = {
  classifyLaunchRoute,
  pathEquals,
  getWrapperProcessName,
  launchBackupKey,
  getLauncherMonitorPath,
  backupOriginalLaunchFields,
  isWrapperShortcutPathForGame
}
