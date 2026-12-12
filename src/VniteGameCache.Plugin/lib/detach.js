const path = require('path')
const fs = require('fs')
const pluginState = require('./state')

const { scanTakeoverResidue } = require('./consistency')
const { safeGetGameLocal, structuredCloneSafe } = require('./game-documents')
const { launchBackupKey } = require('./routes')
const { setGameLocalWithRollback } = require('./game-writes')
const { runAgentJson } = require('./agent')
const { adoptExistingVniteGames } = require('./adoption')
const { writeAdoptDiagnostics } = require('./diagnostics')
const { valueLooksVgcTakeover, findVgcTakeoverEvidence } = require('./takeover-evidence')
const { getLocalAppDataRoot } = require('./paths')
const { isPathUnderRoot } = require('./launch-source')

async function clearTakeoverProperties({ apply, payload }) {
  const scan = await scanTakeoverResidue(payload)
  if (!apply) {
    return { mode: 'dry_run', scan, timestamp_utc: new Date().toISOString() }
  }

  const gameDb = pluginState.apiRef?.GameDB
  if (!gameDb || typeof gameDb.setGameLocal !== 'function') {
    return { mode: 'apply', cleared_count: 0, failed: [], scan, reason: 'GameDB is unavailable' }
  }

  const selected = selectClearTakeoverTargets(scan)
  const cleared = []
  const failed = []
  for (const item of selected) {
    try {
      const local = await safeGetGameLocal(gameDb, item.game_id)
      const internal = await pluginState.apiRef.PluginDB.getValue(`internalGameId:${item.game_id}`, null)
      const launchBackup = await pluginState.apiRef.PluginDB.getValue(launchBackupKey(item.game_id), null)
      await pluginState.apiRef.PluginDB.setValue(`takeoverClearBackup:${item.game_id}`, {
        game_id: item.game_id,
        local_doc: local,
        internal_mapping: internal,
        launch_backup: launchBackup,
        cleared_utc: new Date().toISOString()
      })
      const nextLocal = createClearedTakeoverLocalDoc(local, item)
      await setGameLocalWithRollback(gameDb, item.game_id, local, nextLocal, 'clear_takeover_properties')
      const shortcutResult = deleteVgcShortcutForGame(item.game_id, item.shortcut_path)
      await clearPluginDbTakeoverKeys(item.game_id, internal, local)
      let deleteResult = null
      if (payload.delete_plugin_record) {
        deleteResult = await runAgentJson('game-delete', ['--game-id', item.game_id])
        if (deleteResult.exit_code !== 0 || deleteResult.result?.success !== true) {
          throw new Error(`VGC record delete failed: ${deleteResult.stderr || deleteResult.stdout || deleteResult.exit_code}`)
        }
      }
      cleared.push({
        game_id: item.game_id,
        name: item.name,
        source_root: nextLocal?.utils?.rootPath || item.source_root || '',
        shortcut_result: shortcutResult,
        sqlite_delete: deleteResult?.result || null
      })
    } catch (error) {
      failed.push({ game_id: item.game_id, name: item.name, error: error.message })
    }
  }

  let readopt = null
  if (payload.readopt && cleared.length > 0) {
    readopt = await adoptExistingVniteGames({
      apply: true,
      payload: {
        max_count: cleared.length,
        selected_game_ids: cleared.map((item) => item.game_id)
      }
    })
    writeAdoptDiagnostics(readopt, 'clear_takeover_readopt')
  }

  const afterScan = await scanTakeoverResidue(payload)
  return {
    mode: 'apply',
    cleared_count: cleared.length,
    failed_count: failed.length,
    cleared,
    failed,
    scan: afterScan,
    readopt,
    timestamp_utc: new Date().toISOString()
  }
}

function selectClearTakeoverTargets(scan) {
  return [...(scan.residues || []), ...(scan.normal_managed || [])]
}

function createClearedTakeoverLocalDoc(local, residue) {
  const nextLocal = structuredCloneSafe(local || {})
  nextLocal.path = {
    ...(nextLocal.path || {}),
    savePaths: Array.isArray(nextLocal.path?.savePaths) ? nextLocal.path.savePaths : [],
    screenshotPath: nextLocal.path?.screenshotPath || ''
  }
  if (valueLooksVgcTakeover(nextLocal.path.gamePath, '', residue.game_id)) {
    nextLocal.path.gamePath = ''
  }

  const rootPath = nextLocal.utils?.rootPath || residue.root_path || residue.source_root || ''
  nextLocal.utils = {
    ...(nextLocal.utils || {}),
    rootPath
  }
  if (!nextLocal.utils.markPath || valueLooksVgcTakeover(nextLocal.utils.markPath, '', residue.game_id)) {
    nextLocal.utils.markPath = rootPath
  }

  if (nextLocal.launcher && findVgcTakeoverEvidence(nextLocal, '', residue.game_id).has_takeover) {
    nextLocal.launcher = structuredCloneSafe(nextLocal.launcher)
    nextLocal.launcher.mode = ''
    nextLocal.launcher.fileConfig = {
      ...(nextLocal.launcher.fileConfig || {}),
      path: '',
      args: [],
      monitorMode: '',
      monitorPath: ''
    }
    nextLocal.launcher.scriptConfig = {
      ...(nextLocal.launcher.scriptConfig || {}),
      workingDirectory: valueLooksVgcTakeover(nextLocal.launcher.scriptConfig?.workingDirectory, '', residue.game_id)
        ? ''
        : (nextLocal.launcher.scriptConfig?.workingDirectory || ''),
      command: [],
      monitorMode: '',
      monitorPath: ''
    }
    nextLocal.launcher.urlConfig = {
      ...(nextLocal.launcher.urlConfig || {}),
      monitorMode: '',
      monitorPath: ''
    }
    nextLocal.launcher.useMagpie = Boolean(nextLocal.launcher.useMagpie)
  }
  return nextLocal
}

async function clearPluginDbTakeoverKeys(gameId, internal, local) {
  await pluginState.apiRef.PluginDB.setValue(`internalGameId:${gameId}`, null)
  await pluginState.apiRef.PluginDB.setValue(launchBackupKey(gameId), null)
  const roots = [
    internal?.source_root,
    internal?.archive_path,
    local?.utils?.rootPath,
    local?.utils?.markPath
  ].filter(Boolean)
  for (const root of roots) {
    await pluginState.apiRef.PluginDB.setValue(`vniteGameId:${root}`, null)
  }
}

function deleteVgcShortcutForGame(gameId, shortcutPath) {
  const candidates = []
  if (shortcutPath) candidates.push(shortcutPath)
  const launcherRoot = path.join(getLocalAppDataRoot(), 'launchers')
  try {
    if (fs.existsSync(launcherRoot)) {
      for (const file of fs.readdirSync(launcherRoot)) {
        if (file.toLowerCase().endsWith('.lnk') && file.toLowerCase().includes(String(gameId).toLowerCase())) {
          candidates.push(path.join(launcherRoot, file))
        }
      }
    }
  } catch {
  }

  const deleted = []
  const skipped = []
  for (const candidate of [...new Set(candidates)]) {
    try {
      if (!fs.existsSync(candidate)) continue
      if (!isPathUnderRoot(candidate, launcherRoot)) {
        skipped.push({ path: candidate, reason: 'outside_vgc_launcher_root' })
        continue
      }
      if (!path.basename(candidate).toLowerCase().includes(String(gameId).toLowerCase())) {
        skipped.push({ path: candidate, reason: 'ownership_not_confirmed' })
        continue
      }
      fs.rmSync(candidate, { force: true })
      deleted.push(candidate)
    } catch (error) {
      skipped.push({ path: candidate, reason: error.message })
    }
  }
  return { deleted, skipped }
}

const { guardRouteWrite } = require('./route-guard')
module.exports = {
  clearTakeoverProperties: guardRouteWrite(clearTakeoverProperties),
  createClearedTakeoverLocalDoc,
  selectClearTakeoverTargets
}
