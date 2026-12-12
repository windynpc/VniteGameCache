const path = require('path')
const pluginState = require('./state')

const { getWrapperLauncherPath, readSqliteGameIdentityMap, findVgcTakeoverEvidence } = require('./takeover-evidence')
const { log } = require('./logs')
const { validateWrapperLauncherPath, setGameLocalWithRollback, requireAgentSuccess } = require('./game-writes')
const { getExistingAdoptRoots } = require('./source-roots')
const {
  safeGetGameLocal,
  isManagedGame,
  createSourceGameLocalDoc,
  createWrapperManagedGameLocalDoc
} = require('./game-documents')
const {
  classifyLaunchRoute,
  launchBackupKey,
  getWrapperProcessName,
  getLauncherMonitorPath,
  pathEquals
} = require('./routes')
const { isPerGameWrapperManagedLocalDoc, getPerGameWrappersRoot } = require('./wrapper-identity')
const {
  getLocalExecutablePath,
  getLocalSourceRoot,
  validateAdoptRoot,
  getLocalDirectoryRoot,
  resolveAdoptLaunchSource,
  isWrapperManagedLocalDocComplete,
  isInternalGameSnapshotCurrent,
  getOriginalScriptJson
} = require('./launch-source')
const { inspectVgcShortcut } = require('./shortcut-inspection')
const { buildCacheRoot } = require('./paths')
const { runAgentJson } = require('./agent')

async function migrateLaunchRoutes({ apply }) {
  const gameDb = pluginState.apiRef?.GameDB
  if (!gameDb || typeof gameDb.getAllGames !== 'function' || typeof gameDb.setGameLocal !== 'function') {
    return { mode: apply ? 'apply' : 'dry_run', migrated_count: 0, candidates: [], reason: 'GameDB is unavailable' }
  }

  let wrapperPath = ''
  try {
    wrapperPath = await getWrapperLauncherPath()
  } catch (error) {
    await log('takeover_residue_wrapper_path_unavailable', { error: error?.message || String(error) })
  }
  await validateWrapperLauncherPath(wrapperPath)
  const roots = await getExistingAdoptRoots({})
  const allGames = await gameDb.getAllGames()
  const candidates = []
  const skipped = []
  for (const [gameId, gameDoc] of Object.entries(allGames || {})) {
    const local = await safeGetGameLocal(gameDb, gameId)
    const status = classifyLaunchRoute(local, wrapperPath, gameId)
    if (isPerGameWrapperManagedLocalDoc(local, gameId, getPerGameWrappersRoot())) continue
    if (!isManagedGame(gameDoc) && status !== 'WrapperManaged') continue

    const internal = await pluginState.apiRef.PluginDB.getValue(`internalGameId:${gameId}`, null)
    const backup = await pluginState.apiRef.PluginDB.getValue(launchBackupKey(gameId), null)
    const backupLocal = backup?.local_doc || null
    const executablePath =
      internal?.executable_path ||
      backup?.original_executable_path ||
      getLocalExecutablePath(backupLocal)
    if (!executablePath) continue

    const game = {
      game_id: gameId,
      display_name: gameDoc?.metadata?.name || gameId,
      source_root:
        internal?.source_root ||
        getLocalSourceRoot(backupLocal, executablePath),
      archive_path: internal?.archive_path || '',
      cache_root: internal?.cache_root || '',
      executable_path: executablePath,
      launch_mode: internal?.launch_mode || 'Direct'
    }
    const guard = validateAdoptRoot(game.source_root, roots)
    if (!guard.allowed) {
      skipped.push({
        game_id: gameId,
        source_root: game.source_root,
        reason: guard.reason
      })
      continue
    }
    const expectedMonitorPath = getWrapperProcessName(wrapperPath)
    const currentMonitorPath = getLauncherMonitorPath(local)
    const monitorNeedsMigration = status === 'WrapperManaged' &&
      expectedMonitorPath &&
      !pathEquals(currentMonitorPath, expectedMonitorPath)
    if (status === 'WrapperManaged' && !monitorNeedsMigration) continue
    const migrationStatus = monitorNeedsMigration ? 'WrapperManagedLegacyMonitor' : status
    candidates.push({
      game_id: gameId,
      status: migrationStatus,
      current_path: local?.launcher?.fileConfig?.path || local?.path?.gamePath || '',
      target_path: wrapperPath,
      current_monitor_path: currentMonitorPath,
      target_monitor_path: expectedMonitorPath
    })
    if (apply) {
      await setGameLocalWithRollback(
        gameDb,
        gameId,
        local || createSourceGameLocalDoc(game),
        await createWrapperManagedGameLocalDoc(game, wrapperPath, local),
        'migration'
      )
    }
  }

  return {
    mode: apply ? 'apply' : 'dry_run',
    migrated_count: apply ? candidates.length : 0,
    candidate_count: candidates.length,
    candidates,
    skipped,
    timestamp_utc: new Date().toISOString()
  }
}

async function adoptExistingVniteGames({ apply, payload }) {
  const gameDb = pluginState.apiRef?.GameDB
  if (!gameDb || typeof gameDb.getAllGames !== 'function' || typeof gameDb.setGameLocal !== 'function') {
    return { mode: apply ? 'apply' : 'dry_run', adopted_count: 0, candidates: [], reason: 'GameDB is unavailable' }
  }

  const wrapperPath = await getWrapperLauncherPath()
  await validateWrapperLauncherPath(wrapperPath)
  const cacheRoot = payload.cache_root || (await pluginState.apiRef.PluginDB.getValue('defaultCacheRoot', ''))
  if (!cacheRoot) throw new Error('Default Cache Root is not configured')
  const roots = await getExistingAdoptRoots(payload)
  if (roots.length === 0) {
    return { mode: apply ? 'apply' : 'dry_run', adopted_count: 0, candidates: [], reason: 'No adopt root is configured' }
  }

  const allGames = await gameDb.getAllGames()
  const candidates = []
  const skipped = []
  const maxCount = Number(payload.max_count || payload.maxCount || 0)
  const selectedIds = new Set((payload.selected_game_ids || payload.game_ids || [])
    .map((value) => String(value || '').toLowerCase())
    .filter(Boolean))
  const sqlite = await readSqliteGameIdentityMap()
  let applied = 0
  const failed = []
  const stats = createTakeoverStats()
  for (const [gameId, gameDoc] of Object.entries(allGames || {})) {
    if (selectedIds.size > 0 && !selectedIds.has(String(gameId).toLowerCase())) continue
    stats.scanned++
    const local = await safeGetGameLocal(gameDb, gameId)
    const internal = await pluginState.apiRef.PluginDB.getValue(`internalGameId:${gameId}`, null)
    if (internal?.archive_path || isPerGameWrapperManagedLocalDoc(local, gameId)) continue
    const sqliteRecord = sqlite.byGameId.get(gameId.toLowerCase()) || sqlite.byVniteGameId.get(gameId.toLowerCase()) || null
    const takeoverEvidence = findVgcTakeoverEvidence(local, wrapperPath, gameId)
    if (takeoverEvidence.has_takeover) {
      const shortcut = await inspectVgcShortcut(takeoverEvidence.shortcut_path, wrapperPath, gameId, sqlite)
      if (!sqliteRecord || !internal || !shortcut.valid) {
        stats.takeover_residue++
        skipped.push({
          game_id: gameId,
          name: gameDoc?.metadata?.name || gameId,
          source_root: getLocalDirectoryRoot(local),
          reason: 'takeover_residue',
          candidates: takeoverEvidence.evidence.map((item) => ({ name: `${item.field}: ${item.value}` }))
        })
        continue
      }
    }

    const resolved = resolveAdoptLaunchSource(local, roots, gameDoc?.metadata?.name || gameId, sqliteRecord)
    if (!resolved.executable_path) {
      incrementTakeoverSkipStat(stats, resolved.reason)
      if (resolved.source_root || resolved.reason !== 'missing_source_root') {
        skipped.push({
          game_id: gameId,
          name: gameDoc?.metadata?.name || gameId,
          source_root: resolved.source_root || '',
          reason: resolved.reason,
          candidates: resolved.candidates || []
        })
      }
      continue
    }

    const executablePath = resolved.executable_path
    const sourceRoot = resolved.source_root
    const game = {
      game_id: gameId,
      display_name: gameDoc?.metadata?.name || path.basename(sourceRoot),
      source_root: sourceRoot,
      cache_root: internal?.cache_root || buildCacheRoot(cacheRoot, path.basename(sourceRoot), gameId),
      executable_path: executablePath,
      launch_mode: 'Direct'
    }
    const status = classifyLaunchRoute(local, wrapperPath, gameId)
    const wrapperComplete = isWrapperManagedLocalDocComplete(local, wrapperPath, gameId, game)
    const internalCurrent = isInternalGameSnapshotCurrent(internal, game)
    if (status === 'WrapperManaged' && wrapperComplete && internalCurrent) continue

    candidates.push({
      game_id: gameId,
      name: gameDoc?.metadata?.name || gameId,
      source_root: game.source_root,
      executable_path: game.executable_path,
      cache_root: game.cache_root,
      status: wrapperComplete && !internalCurrent ? `${status}:SourceChanged` : wrapperComplete ? status : `${status}:NeedsRewrite`,
      current_path: executablePath,
      original_launcher_mode: local?.launcher?.mode || '',
      resolution: resolved.resolution
    })

    if (apply && (!Number.isFinite(maxCount) || maxCount <= 0 || applied < maxCount)) {
      try {
        const upsertArgs = [
          '--game-id', game.game_id,
          '--source-root', game.source_root,
          '--cache-root', game.cache_root,
          '--executable-path', game.executable_path,
          '--display-name', gameDoc?.metadata?.name || path.basename(sourceRoot)
        ]
        const originalScriptJson = getOriginalScriptJson(local)
        if (originalScriptJson) {
          upsertArgs.push('--original-script-json', originalScriptJson)
        }
        const upsert = requireAgentSuccess(await runAgentJson('game-upsert', upsertArgs), 'game-upsert').result || {}
        const persistedGame = {
          ...game,
          internal_record_id: upsert.game_id || game.game_id,
          cache_root: upsert.cache_root || game.cache_root,
          source_root: upsert.source_root || game.source_root,
          executable_path: upsert.executable_path || game.executable_path
        }
        await setGameLocalWithRollback(
          gameDb,
          gameId,
          local || createSourceGameLocalDoc(game),
          await createWrapperManagedGameLocalDoc(game, wrapperPath, local),
          'adopt_existing'
        )
        await pluginState.apiRef.PluginDB.setValue(`internalGameId:${gameId}`, {
          internal_record_id: persistedGame.internal_record_id,
          source_root: persistedGame.source_root,
          cache_root: persistedGame.cache_root,
          executable_path: persistedGame.executable_path,
          launch_mode: game.launch_mode,
          adopted_existing_vnite_game: true,
          updated_utc: new Date().toISOString()
        })
        await pluginState.apiRef.PluginDB.setValue(`vniteGameId:${game.source_root}`, gameId)
        applied++
        stats.adopted_success++
      } catch (error) {
        const failure = {
          game_id: gameId,
          name: gameDoc?.metadata?.name || gameId,
          source_root: game.source_root,
          executable_path: game.executable_path,
          reason: classifyAdoptApplyFailure(error),
          error: error.message
        }
        failed.push(failure)
        stats.real_failures++
        if (failure.reason === 'shortcut_creation_failed') stats.shortcut_creation_failed++
        await log('adopt_existing_game_failed', failure)
      }
    }
  }

  return {
    mode: apply ? 'apply' : 'dry_run',
    adopted_count: apply ? applied : 0,
    candidate_count: candidates.length,
    remaining_count: apply ? Math.max(0, candidates.length - applied) : candidates.length,
    roots,
    candidates,
    skipped,
    failed,
    stats,
    timestamp_utc: new Date().toISOString()
  }
}

function createTakeoverStats() {
  return {
    scanned: 0,
    adopted_success: 0,
    shortcut_creation_failed: 0,
    executable_confirmation_required: 0,
    root_missing: 0,
    takeover_residue: 0,
    ignored: 0,
    suspended: 0,
    real_failures: 0,
    launch_routes_checked: 0,
    launch_routes_resolved: 0,
    launch_routes_unresolved: 0,
    legacy_arguments_detected: 0,
    malformed_arguments: 0,
    migrated_shortcuts: 0,
    migration_failures: 0
  }
}

function incrementTakeoverSkipStat(stats, reason) {
  if (reason === 'missing_source_root' || reason === 'outside_adopt_roots') stats.root_missing++
  else if (reason === 'ambiguous_executable_candidates' || reason === 'low_confidence_executable_candidate') stats.executable_confirmation_required++
  else if (reason === 'ignored') stats.ignored++
  else if (reason === 'suspended') stats.suspended++
}

function classifyAdoptApplyFailure(error) {
  const message = error?.message || ''
  if (message.includes('Failed to create wrapper shortcut')) return 'shortcut_creation_failed'
  if (message.includes('rollback')) return 'rollback_failed'
  if (message.includes('game-upsert')) return 'sqlite_upsert_failed'
  return 'apply_failed'
}

const { guardRouteWrite } = require('./route-guard')
module.exports = {
  migrateLaunchRoutes: guardRouteWrite(migrateLaunchRoutes, options => options.apply),
  adoptExistingVniteGames: guardRouteWrite(adoptExistingVniteGames, options => options.apply),
  createTakeoverStats
}
