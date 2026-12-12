const pluginState = require('./state')

const {
  isManagedGame,
  safeGetGameLocal,
  createWrapperManagedGameLocalDoc,
  createSourceGameLocalDoc
} = require('./game-documents')
const { launchBackupKey, getLauncherMonitorPath } = require('./routes')
const { getWrapperLauncherPath, readSqliteGameIdentityMap, findVgcTakeoverEvidence } = require('./takeover-evidence')
const { inspectVgcShortcut, resolveShortcutGameRecord } = require('./shortcut-inspection')
const { isWrapperManagedLocalDocComplete, getLocalDirectoryRoot } = require('./launch-source')
const {
  buildTakeoverEnvironmentSnapshot,
  mergeTakeoverStats,
  mapAdoptSkipToConsistencyStatus
} = require('./environment')
const { adoptExistingVniteGames } = require('./adoption')
const { validateWrapperLauncherPath, setGameLocalWithRollback } = require('./game-writes')

async function restoreLaunchRoutes() {
  const gameDb = pluginState.apiRef?.GameDB
  if (!gameDb || typeof gameDb.getAllGames !== 'function' || typeof gameDb.setGameLocal !== 'function') {
    return { restored_count: 0, restored: [], reason: 'GameDB is unavailable' }
  }

  const allGames = await gameDb.getAllGames()
  const restored = []
  for (const [gameId, gameDoc] of Object.entries(allGames || {})) {
    if (!isManagedGame(gameDoc)) continue
    const backup = await pluginState.apiRef.PluginDB.getValue(launchBackupKey(gameId), null)
    if (!backup?.local_doc) continue
    await gameDb.setGameLocal(gameId, backup.local_doc)
    restored.push({ game_id: gameId, restored_from: backup.reason || 'backup' })
  }

  return { restored_count: restored.length, restored, timestamp_utc: new Date().toISOString() }
}

async function scanTakeoverResidue(payload = {}) {
  const gameDb = pluginState.apiRef?.GameDB
  if (!gameDb || typeof gameDb.getAllGames !== 'function') {
    return { status: 'unavailable', reason: 'GameDB is unavailable', scanned_count: 0, residue_count: 0, residues: [] }
  }

  const wrapperPath = await getWrapperLauncherPath()
  const sqlite = await readSqliteGameIdentityMap()
  const allGames = await gameDb.getAllGames()
  const selectedIds = new Set((payload.selected_game_ids || payload.game_ids || [])
    .map((value) => String(value || '').toLowerCase())
    .filter(Boolean))
  const residues = []
  const normalManaged = []
  const skipped = []
  let scanned = 0

  for (const [gameId, gameDoc] of Object.entries(allGames || {})) {
    if (selectedIds.size > 0 && !selectedIds.has(String(gameId).toLowerCase())) continue
    scanned++
    const local = await safeGetGameLocal(gameDb, gameId)
    const internal = await pluginState.apiRef.PluginDB.getValue(`internalGameId:${gameId}`, null)
    const sqliteRecord = sqlite.byGameId.get(gameId.toLowerCase()) || sqlite.byVniteGameId.get(gameId.toLowerCase()) || null
    const evidence = findVgcTakeoverEvidence(local, wrapperPath, gameId)
    const shortcut = await inspectVgcShortcut(evidence.shortcut_path, wrapperPath, gameId, sqlite)
    const localDocComplete = Boolean(sqliteRecord) &&
      isWrapperManagedLocalDocComplete(local, wrapperPath, gameId, sqliteRecord)
    const normal = evidence.has_takeover &&
      Boolean(sqliteRecord) &&
      Boolean(internal) &&
      shortcut.valid &&
      localDocComplete

    if (normal) {
      normalManaged.push({
        game_id: gameId,
        name: gameDoc?.metadata?.name || gameId,
        shortcut_path: evidence.shortcut_path,
        sqlite_game_id: sqliteRecord.game_id
      })
      continue
    }

    if (!evidence.has_takeover) {
      skipped.push({
        game_id: gameId,
        name: gameDoc?.metadata?.name || gameId,
        status: 'unmanaged_or_clean'
      })
      continue
    }

    residues.push({
      game_id: gameId,
      name: gameDoc?.metadata?.name || gameId,
      source_root: getLocalDirectoryRoot(local),
      root_path: local?.utils?.rootPath || '',
      mark_path: local?.utils?.markPath || '',
      game_path: local?.path?.gamePath || '',
      launcher_mode: local?.launcher?.mode || '',
      launcher_path: local?.launcher?.fileConfig?.path || '',
      monitor_path: getLauncherMonitorPath(local),
      shortcut_path: evidence.shortcut_path,
      sqlite_exists: Boolean(sqliteRecord),
      plugin_db_exists: Boolean(internal),
      local_doc_complete: localDocComplete,
      shortcut_exists: shortcut.exists,
      shortcut_valid: shortcut.valid,
      shortcut_status: shortcut.status,
      shortcut_parsed_game_id: shortcut.parsed_game_id,
      shortcut_resolved_game_id: shortcut.resolved_game_id,
      evidence: evidence.evidence,
      classification: Boolean(sqliteRecord) || Boolean(internal) ? 'HighProbabilityTakeoverResidue' : 'ConfirmedTakeoverResidue'
    })
  }

  return {
    status: residues.length > 0 ? 'needs_action' : 'ok',
    scanned_count: scanned,
    residue_count: residues.length,
    normal_managed_count: normalManaged.length,
    sqlite_available: sqlite.available,
    sqlite_error: sqlite.error,
    residues,
    normal_managed: normalManaged,
    skipped,
    timestamp_utc: new Date().toISOString()
  }
}

async function runTakeoverConsistency({ apply, payload }) {
  const environment = await buildTakeoverEnvironmentSnapshot()
  const shortcutMigration = await migrateShortcutArgumentContract({ apply, payload })
  const residue = await scanTakeoverResidue(payload)
  const adopt = await adoptExistingVniteGames({ apply, payload })
  const stats = mergeTakeoverStats(adopt.stats, residue, shortcutMigration)
  const rows = []

  for (const item of residue.residues || []) {
    const status = !item.shortcut_valid
      ? (item.shortcut_status || 'ShortcutBroken')
      : !item.sqlite_exists || !item.plugin_db_exists
        ? 'MappingMissing'
        : !item.local_doc_complete
          ? 'LaunchFieldsIncomplete'
          : 'TakeoverResidue'
    const issue = !item.shortcut_valid
      ? `Wrapper 快捷方式不可用：${item.shortcut_status || 'ShortcutBroken'}`
      : !item.sqlite_exists || !item.plugin_db_exists
        ? 'Vnite 启动字段残留但 SQLite/PluginDB 映射不完整'
        : !item.local_doc_complete
          ? 'Vnite 启动字段不完整，需要回写游戏路径与 Wrapper 启动字段'
          : 'Vnite 启动字段存在接管残留'
    rows.push({
      game_id: item.game_id,
      name: item.name,
      status,
      issue,
      source_root: item.source_root,
      shortcut_path: item.shortcut_path
    })
  }

  for (const item of adopt.skipped || []) {
    rows.push({
      game_id: item.game_id,
      name: item.name,
      status: mapAdoptSkipToConsistencyStatus(item.reason),
      issue: item.reason,
      source_root: item.source_root,
      candidates: item.candidates || []
    })
  }

  for (const item of adopt.failed || []) {
    rows.push({
      game_id: item.game_id,
      name: item.name,
      status: item.reason === 'shortcut_creation_failed' ? 'ShortcutBroken' : 'EnvironmentMismatch',
      issue: item.error,
      source_root: item.source_root,
      executable_path: item.executable_path
    })
  }

  for (const item of adopt.candidates || []) {
    if (apply && !(adopt.failed || []).some((failed) => failed.game_id === item.game_id)) continue
    rows.push({
      game_id: item.game_id,
      name: item.name,
      status: 'RebindRequired',
      issue: '需要写入或重写 Wrapper 启动链路',
      source_root: item.source_root,
      executable_path: item.executable_path
    })
  }

  if (!environment.ok) {
    rows.unshift({
      game_id: '',
      name: 'VGC 环境',
      status: 'EnvironmentMismatch',
      issue: environment.issues.join('; '),
      source_root: '',
      executable_path: environment.wrapper_path || ''
    })
  }

  const status = !environment.ok || rows.some((row) => row.status !== 'HealthyTakeover')
    ? 'needs_action'
    : 'ok'
  return {
    mode: apply ? 'repair' : 'scan',
    status,
    environment,
    stats,
    rows,
    shortcut_migration: shortcutMigration,
    adopt,
    residue,
    timestamp_utc: new Date().toISOString()
  }
}

async function migrateShortcutArgumentContract({ apply, payload }) {
  const result = {
    mode: apply ? 'apply' : 'dry_run',
    scanned: 0,
    canonical: 0,
    legacy_single_quoted: 0,
    legacy_double_quoted: 0,
    malformed: 0,
    rebuilt: 0,
    verified: 0,
    failed: 0,
    rolled_back: 0,
    candidates: [],
    failed_items: [],
    timestamp_utc: new Date().toISOString()
  }
  const gameDb = pluginState.apiRef?.GameDB
  if (!gameDb || typeof gameDb.getAllGames !== 'function') {
    result.reason = 'GameDB is unavailable'
    return result
  }
  let wrapperPath = ''
  try {
    wrapperPath = await getWrapperLauncherPath()
    await validateWrapperLauncherPath(wrapperPath)
  } catch (error) {
    result.reason = error.message
    return result
  }
  const sqlite = await readSqliteGameIdentityMap()
  const allGames = await gameDb.getAllGames()
  const selectedIds = new Set((payload.selected_game_ids || payload.game_ids || [])
    .map((value) => String(value || '').toLowerCase())
    .filter(Boolean))

  for (const [gameId, gameDoc] of Object.entries(allGames || {})) {
    if (selectedIds.size > 0 && !selectedIds.has(String(gameId).toLowerCase())) continue
    const local = await safeGetGameLocal(gameDb, gameId)
    const evidence = findVgcTakeoverEvidence(local, wrapperPath, gameId)
    if (!evidence.has_takeover || !evidence.shortcut_path) continue

    result.scanned++
    const shortcut = await inspectVgcShortcut(evidence.shortcut_path, wrapperPath, gameId, sqlite)
    if (shortcut.valid) {
      result.canonical++
      result.verified++
      continue
    }
    if (shortcut.status === 'ShortcutArgumentsLegacyQuoted') {
      if (/--game-id\s+'[^']+'|--game-id='[^']+'/i.test(shortcut.arguments)) result.legacy_single_quoted++
      else result.legacy_double_quoted++
    } else if (shortcut.status === 'ShortcutArgumentsMalformed' || shortcut.status === 'ShortcutArgumentsMissing') {
      result.malformed++
    } else {
      continue
    }

    result.candidates.push({
      game_id: gameId,
      name: gameDoc?.metadata?.name || gameId,
      shortcut_path: evidence.shortcut_path,
      status: shortcut.status,
      arguments: shortcut.arguments
    })
    if (!apply) continue

    try {
      const record = sqlite.byGameId.get(String(gameId).toLowerCase()) ||
        sqlite.byVniteGameId.get(String(gameId).toLowerCase()) ||
        (shortcut.parsed_game_id ? resolveShortcutGameRecord(shortcut.parsed_game_id, sqlite) : null)
      if (!record) throw new Error('ShortcutGameIdUnresolved')
      const game = {
        game_id: record.game_id || gameId,
        display_name: gameDoc?.metadata?.name || record.display_name || gameId,
        source_root: record.source_root || getLocalDirectoryRoot(local),
        cache_root: record.cache_root || '',
        executable_path: record.executable_path || '',
        launch_mode: record.launch_mode || 'Direct'
      }
      const nextLocal = await createWrapperManagedGameLocalDoc(game, wrapperPath, local)
      await setGameLocalWithRollback(gameDb, gameId, local || createSourceGameLocalDoc(game), nextLocal, 'shortcut_argument_contract_migration')
      const verified = await inspectVgcShortcut(nextLocal.launcher?.fileConfig?.path || nextLocal.path?.gamePath, wrapperPath, game.game_id, sqlite)
      if (!verified.valid) throw new Error(`readback_failed:${verified.status}`)
      result.rebuilt++
      result.verified++
    } catch (error) {
      result.failed++
      result.failed_items.push({
        game_id: gameId,
        shortcut_path: evidence.shortcut_path,
        error: error.message
      })
    }
  }
  return result
}

module.exports = { restoreLaunchRoutes, scanTakeoverResidue, runTakeoverConsistency }
