const fs = require('fs')
const path = require('path')

const { backupOriginalLaunchFields, pathEquals } = require('./routes')
const { safeGetGameLocal } = require('./game-documents')
const { log } = require('./logs')

async function validateWrapperLauncherPath(wrapperPath) {
  if (!wrapperPath || !fs.existsSync(wrapperPath)) {
    throw new Error(`Wrapper Launcher path does not exist: ${wrapperPath || '<empty>'}`)
  }
  const extension = path.extname(wrapperPath).toLowerCase()
  if (extension !== '.exe' && extension !== '.dll') {
    throw new Error(`Wrapper Launcher must be an .exe or .dll: ${wrapperPath}`)
  }
}

async function setGameLocalWithRollback(gameDb, gameId, originalLocal, nextLocal, reason) {
  await backupOriginalLaunchFields(gameId, originalLocal, reason)
  try {
    await writeFullGameLocal(gameDb, gameId, nextLocal)
    const readback = await safeGetGameLocal(gameDb, gameId)
    if (typeof gameDb.getGameLocal === 'function' && !isGameLocalWriteVerified(readback, nextLocal)) {
      throw new Error('Vnite launch field write verification failed')
    }
    await log('launch_route_write_verified', {
      game_id: gameId,
      reason,
      mode: nextLocal?.launcher?.mode || '',
      game_path: nextLocal?.path?.gamePath || '',
      launcher_path: nextLocal?.launcher?.fileConfig?.path || '',
      root_path: nextLocal?.utils?.rootPath || ''
    })
  } catch (error) {
    await rollbackGameLocalAfterFailure(gameDb, gameId, originalLocal, reason, error)
    throw error
  }
}

async function writeFullGameLocal(gameDb, gameId, nextLocal) {
  if (typeof gameDb.setGameLocal !== 'function') {
    throw new Error('GameDB cannot write game local document')
  }
  await gameDb.setGameLocal(gameId, nextLocal)
  if (typeof gameDb.setGameLocalValue !== 'function') return

  const values = [
    ['path.gamePath', nextLocal?.path?.gamePath || ''],
    ['path.savePaths', Array.isArray(nextLocal?.path?.savePaths) ? nextLocal.path.savePaths : []],
    ['path.screenshotPath', nextLocal?.path?.screenshotPath || ''],
    ['launcher.mode', nextLocal?.launcher?.mode || ''],
    ['launcher.fileConfig', nextLocal?.launcher?.fileConfig || {}],
    ['launcher.urlConfig', nextLocal?.launcher?.urlConfig || {}],
    ['launcher.scriptConfig', nextLocal?.launcher?.scriptConfig || {}],
    ['launcher.useMagpie', Boolean(nextLocal?.launcher?.useMagpie)],
    ['utils.markPath', nextLocal?.utils?.markPath || ''],
    ['utils.rootPath', nextLocal?.utils?.rootPath || '']
  ]

  for (const [key, value] of values) {
    await gameDb.setGameLocalValue(gameId, key, value)
  }
}

function isGameLocalWriteVerified(actual, expected) {
  if (!actual || !expected) return false
  return actual.launcher?.mode === expected.launcher?.mode &&
    pathEquals(actual.path?.gamePath, expected.path?.gamePath) &&
    pathEquals(actual.launcher?.fileConfig?.path, expected.launcher?.fileConfig?.path) &&
    pathEquals(actual.launcher?.fileConfig?.monitorPath, expected.launcher?.fileConfig?.monitorPath) &&
    pathEquals(actual.launcher?.scriptConfig?.workingDirectory, expected.launcher?.scriptConfig?.workingDirectory) &&
    pathEquals(actual.utils?.rootPath, expected.utils?.rootPath) &&
    pathEquals(actual.utils?.markPath, expected.utils?.markPath)
}

async function rollbackGameLocalAfterFailure(gameDb, gameId, originalLocal, reason, originalError) {
  try {
    if (originalLocal) {
      await gameDb.setGameLocal(gameId, originalLocal)
    }
    await log('launch_route_write_rollback', {
      game_id: gameId,
      reason,
      error: originalError.message
    })
  } catch (rollbackError) {
    await log('launch_route_write_rollback_failed', {
      game_id: gameId,
      reason,
      error: originalError.message,
      rollback_error: rollbackError.message
    })
  }
}

function requireAgentSuccess(result, command) {
  if (!result || result.exit_code !== 0 || result.result?.success === false) {
    throw new Error(`${command} failed before writing Vnite launch fields: ${result?.stderr || result?.result?.error || result?.exit_code}`)
  }
  return result
}

module.exports = {
  validateWrapperLauncherPath,
  setGameLocalWithRollback,
  requireAgentSuccess,
  writeFullGameLocal,
  isGameLocalWriteVerified
}
