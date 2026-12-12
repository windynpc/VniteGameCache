const pluginState = require('./state')

const { validateAdoptRoot } = require('./launch-source')
const { getExistingAdoptRoots } = require('./source-roots')
const { runAgentJson } = require('./agent')
const { getWrapperLauncherPath } = require('./takeover-evidence')
const { validateWrapperLauncherPath, setGameLocalWithRollback } = require('./game-writes')
const {
  isManagedGame,
  createVniteGameDoc,
  safeGetGameLocal,
  createSourceGameLocalDoc,
  createWrapperManagedGameLocalDoc,
  emitGameAdded,
  getVisibilityConfig
} = require('./game-documents')
const { classifyLaunchRoute } = require('./routes')

async function runArchiveImport(payload) {
  const archivePath = String(payload?.archive_path || '').trim()
  const executablePath = String(payload?.executable_relative_path || '').trim()
  const cacheRoot = String(payload?.cache_root || (await pluginState.apiRef.PluginDB.getValue('defaultCacheRoot', ''))).trim()
  if (!archivePath || !executablePath || !cacheRoot) throw new Error('Archive, executable and cache root are required')
  const guard = validateAdoptRoot(archivePath, await getExistingAdoptRoots({}))
  if (!guard.allowed) throw new Error(`Archive is outside configured game roots: ${guard.reason}`)
  const args = ['--archive-path', archivePath, '--executable-relative-path', executablePath, '--cache-root', cacheRoot]
  if (payload?.display_name) args.push('--display-name', String(payload.display_name))
  const result = await runAgentJson('archive-import', args)
  if (result.exit_code !== 0) return result
  return { ...result, vnite_result: await tryApplyVniteEntries(result) }
}

async function tryApplyVniteEntries(importResult) {
  const gameDb = pluginState.apiRef?.GameDB
  const imported = importResult?.result?.imported_games || []
  if (!gameDb) {
    return { mode: 'pending_manifest', reason: 'GameDB is not available in this plugin context', applied_count: 0 }
  }

  const adapter = createVniteGameLibraryAdapter(gameDb)
  if (!adapter.available) {
    return {
      mode: 'pending_manifest',
      reason: adapter.reason,
      available_methods: adapter.availableMethods,
      applied_count: 0
    }
  }

  let applied = 0
  for (const game of imported) {
    await adapter.upsertGame(game)
    applied++
  }
  return { mode: 'real_game_db_set_game', applied_count: applied }
}

function createVniteGameLibraryAdapter(gameDb) {
  const required = ['getAllGames', 'setGame', 'setGameLocal']
  const availableMethods = Object.getOwnPropertyNames(gameDb).filter((key) => typeof gameDb[key] === 'function')
  const missing = required.filter((name) => typeof gameDb[name] !== 'function')
  if (missing.length > 0) {
    return {
      available: false,
      reason: `Required real GameDB methods are missing: ${missing.join(', ')}`,
      availableMethods,
      upsertGame: async () => {
        throw new Error('GameDB adapter is unavailable')
      }
    }
  }

  return {
    available: true,
    reason: '',
    availableMethods,
    upsertGame: async (game) => {
      const wrapperPath = await getWrapperLauncherPath()
      await validateWrapperLauncherPath(wrapperPath)
      const roots = await getExistingAdoptRoots({})
      const guard = validateAdoptRoot(game.archive_path || game.source_root, roots)
      if (!guard.allowed) {
        throw new Error(`Refusing to import Vnite entry outside configured roots: ${guard.reason}`)
      }
      const allGames = await gameDb.getAllGames()
      const existingGame = allGames[game.game_id] || null
      if (game.archive_path && existingGame && !isManagedGame(existingGame)) {
        throw new Error(`Archive Game ID already belongs to an unmanaged Vnite entry: ${game.game_id}`)
      }
      let gameDoc = existingGame
      if (!existingGame) {
        gameDoc = createVniteGameDoc(game)
        await gameDb.setGame(game.game_id, gameDoc)
      }
      const existingLocal = await safeGetGameLocal(gameDb, game.game_id)
      await setGameLocalWithRollback(
        gameDb,
        game.game_id,
        existingLocal || createSourceGameLocalDoc(game),
        await createWrapperManagedGameLocalDoc(game, wrapperPath),
        'import'
      )
      emitGameAdded(game.game_id, gameDoc)
      await pluginState.apiRef.PluginDB.setValue(`vniteGameId:${game.archive_path || game.source_root}`, game.game_id)
      await pluginState.apiRef.PluginDB.setValue(`internalGameId:${game.game_id}`, {
        source_root: game.source_root,
        archive_path: game.archive_path || '',
        cache_root: game.cache_root,
        executable_path: game.executable_path,
        launch_mode: game.launch_mode,
        updated_utc: new Date().toISOString()
      })
    }
  }
}

async function getRendererDiagnostics() {
  const gameDb = pluginState.apiRef?.GameDB
  const configDb = pluginState.apiRef?.ConfigDB
  if (!gameDb || typeof gameDb.getAllGames !== 'function') {
    return { available: false, reason: 'GameDB is unavailable' }
  }

  const allGames = await gameDb.getAllGames()
  const games = []
  for (const [gameId, gameDoc] of Object.entries(allGames || {})) {
    if (!isManagedGame(gameDoc)) continue
    const local = await safeGetGameLocal(gameDb, gameId)
    games.push({
      game_id: gameId,
      name: gameDoc?.metadata?.name || '',
      original_name: gameDoc?.metadata?.originalName || '',
      sort_name: gameDoc?.metadata?.sortName || '',
      add_date: gameDoc?.record?.addDate || '',
      nsfw: gameDoc?.apperance?.nsfw ?? false,
      hide_from_recent_games: gameDoc?.record?.hideFromRecentGames ?? false,
      platforms: gameDoc?.metadata?.platforms || [],
      genres: gameDoc?.metadata?.genres || [],
      game_path: local?.path?.gamePath || '',
      launcher_mode: local?.launcher?.mode || '',
      root_path: local?.utils?.rootPath || '',
      route_status: classifyLaunchRoute(local, local?.launcher?.fileConfig?.path || '', gameId)
    })
  }

  return {
    available: true,
    managed_count: games.length,
    games,
    config: await getVisibilityConfig(configDb),
    timestamp_utc: new Date().toISOString()
  }
}

const { guardRouteWrite } = require('./route-guard')
module.exports = { tryApplyVniteEntries: guardRouteWrite(tryApplyVniteEntries), runArchiveImport: guardRouteWrite(runArchiveImport), getRendererDiagnostics }
