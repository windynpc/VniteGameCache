const path = require('path')
const pluginState = require('./state')

const { runAgentJson } = require('./agent')
const { normalizePath, getLocalAppDataRoot } = require('./paths')
const { pathEquals } = require('./routes')

async function getWrapperLauncherPath() {
  const wrapperPath = (await pluginState.apiRef.PluginDB.getValue('wrapperLauncherPath', '')) || process.env.VGC_WRAPPER_PATH
  if (!wrapperPath) throw new Error('Wrapper Launcher path is not configured')
  return wrapperPath
}

async function readSqliteGameIdentityMap() {
  const result = {
    available: false,
    error: '',
    byGameId: new Map(),
    byVniteGameId: new Map()
  }
  try {
    const list = await runAgentJson('game-list', [])
    if (list.exit_code !== 0 || list.result?.success === false) {
      result.error = list.stderr || list.result?.error || String(list.exit_code)
      return result
    }

    for (const game of list.result?.games || []) {
      if (game?.game_id) result.byGameId.set(String(game.game_id).toLowerCase(), game)
      if (game?.vnite_game_id) result.byVniteGameId.set(String(game.vnite_game_id).toLowerCase(), game)
    }
    result.available = true
    return result
  } catch (error) {
    result.error = error.message
    return result
  }
}

function findVgcTakeoverEvidence(local, wrapperPath, gameId) {
  const fields = [
    ['path.gamePath', local?.path?.gamePath],
    ['launcher.fileConfig.path', local?.launcher?.fileConfig?.path],
    ['launcher.fileConfig.monitorPath', local?.launcher?.fileConfig?.monitorPath],
    ['launcher.scriptConfig.workingDirectory', local?.launcher?.scriptConfig?.workingDirectory],
    ['launcher.scriptConfig.monitorPath', local?.launcher?.scriptConfig?.monitorPath],
    ['launcher.urlConfig.monitorPath', local?.launcher?.urlConfig?.monitorPath],
    ['launcher.scriptConfig.command', Array.isArray(local?.launcher?.scriptConfig?.command) ? local.launcher.scriptConfig.command.join(' ') : '']
  ]
  const evidence = []
  let shortcutPath = ''
  for (const [field, value] of fields) {
    if (!value) continue
    if (valueLooksVgcTakeover(value, wrapperPath, gameId)) {
      evidence.push({ field, value: String(value) })
    }
    if (!shortcutPath && String(value).toLowerCase().endsWith('.lnk')) {
      shortcutPath = String(value)
    }
  }

  return {
    has_takeover: evidence.length > 0,
    shortcut_path: shortcutPath,
    evidence
  }
}

function valueLooksVgcTakeover(value, wrapperPath, gameId) {
  const text = String(value || '')
  const lowered = text.toLowerCase()
  const launcherRoot = normalizePath(path.join(getLocalAppDataRoot(), 'launchers'))
  const normalizedText = normalizePath(text)
  if (wrapperPath && pathEquals(text, wrapperPath)) return true
  if (lowered.includes('vnitegamecache.wrapper')) return true
  if (lowered.includes('--game-id')) return true
  if (lowered.includes('vnite缓存启动')) return true
  if (gameId && lowered.includes(String(gameId).toLowerCase()) && lowered.endsWith('.lnk')) return true
  if (launcherRoot && normalizedText.startsWith(`${launcherRoot}${path.sep}`)) return true
  return false
}

module.exports = {
  getWrapperLauncherPath,
  readSqliteGameIdentityMap,
  findVgcTakeoverEvidence,
  valueLooksVgcTakeover
}
