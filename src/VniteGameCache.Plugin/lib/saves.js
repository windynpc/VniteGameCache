const pluginState = require('./state')

const {
  readGameValue,
  isManagedGame,
  safeGetGameLocal,
  getValueByPath,
  normalizeUserPath,
  writeGameLocalValue
} = require('./game-documents')
const { pathEquals } = require('./routes')

async function probeVniteSaveCapability() {
  const gameDb = pluginState.apiRef?.GameDB
  const ipc = pluginState.apiRef?.ipc
  const result = {
    available: false,
    can_read_save_paths: false,
    can_call_native_backup_ipc: false,
    native_backup_safe_to_use: false,
    reason: '',
    ipc_methods: ipc ? Object.getOwnPropertyNames(Object.getPrototypeOf(ipc)).filter((key) => key !== 'constructor') : [],
    game_db_methods: gameDb ? Object.getOwnPropertyNames(gameDb).filter((key) => typeof gameDb[key] === 'function') : [],
    sampled_games: [],
    timestamp_utc: new Date().toISOString()
  }

  if (!gameDb || typeof gameDb.getAllGames !== 'function') {
    result.reason = 'GameDB is unavailable'
    return result
  }

  result.available = true
  result.can_call_native_backup_ipc = typeof ipc?.invoke === 'function'
  result.native_backup_safe_to_use = result.can_call_native_backup_ipc
  if (!result.can_call_native_backup_ipc) {
    result.reason = 'Plugin API exposes main-process ipc handle/send, but not renderer-style invoke; game:backup-save cannot be safely called from the plugin.'
  }

  const allGames = await gameDb.getAllGames()
  for (const [gameId, gameDoc] of Object.entries(allGames || {})) {
    const savePaths = await readGameLocalValue(gameDb, gameId, 'path.savePaths')
    const saveList = await readGameValue(gameDb, gameId, 'save.saveList')
    result.sampled_games.push({
      game_id: gameId,
      name: gameDoc?.metadata?.name || gameId,
      managed_by_vgc: isManagedGame(gameDoc),
      save_paths_readable: Array.isArray(savePaths),
      save_paths_count: Array.isArray(savePaths) ? savePaths.filter(Boolean).length : 0,
      save_paths: Array.isArray(savePaths) ? savePaths.filter(Boolean) : [],
      save_list_readable: saveList && typeof saveList === 'object',
      save_count: saveList && typeof saveList === 'object' ? Object.keys(saveList).length : 0
    })
  }

  result.can_read_save_paths = result.sampled_games.some((game) => game.save_paths_readable)
  return result
}

async function readGameLocalValue(gameDb, gameId, key) {
  if (typeof gameDb.getGameLocalValue === 'function') {
    return await gameDb.getGameLocalValue(gameId, key)
  }
  const local = await safeGetGameLocal(gameDb, gameId)
  return getValueByPath(local, key)
}

async function appendVniteSavePath(request) {
  if (request?.command && request.command !== 'append-vnite-save-path') {
    throw new Error(`Unsupported save path command: ${request.command}`)
  }

  const gameId = String(request?.game_id || request?.gameId || '').trim()
  const savePath = normalizeUserPath(request?.save_path || request?.savePath || '')
  if (!gameId) throw new Error('Missing game_id')
  if (!savePath) throw new Error('Missing save_path')

  const gameDb = pluginState.apiRef?.GameDB
  if (!gameDb) throw new Error('GameDB is unavailable')

  const local = await safeGetGameLocal(gameDb, gameId)
  if (!local) throw new Error(`Game local config not found: ${gameId}`)

  const existingRaw = await readGameLocalValue(gameDb, gameId, 'path.savePaths')
  const existing = Array.isArray(existingRaw) ? existingRaw.filter(Boolean).map((item) => String(item)) : []
  const exists = existing.some((item) => pathEquals(item, savePath))
  const next = exists ? existing : [...existing, savePath]

  await pluginState.apiRef.PluginDB.setValue(`savePathBackup:${gameId}`, {
    game_id: gameId,
    original_save_paths: existing,
    requested_save_path: savePath,
    timestamp_utc: new Date().toISOString()
  })

  if (!exists) {
    await writeGameLocalValue(gameDb, gameId, 'path.savePaths', next, local)
  }

  return {
    success: true,
    game_id: gameId,
    appended: !exists,
    save_path: savePath,
    save_paths: next,
    timestamp_utc: new Date().toISOString()
  }
}

module.exports = { probeVniteSaveCapability, appendVniteSavePath }
