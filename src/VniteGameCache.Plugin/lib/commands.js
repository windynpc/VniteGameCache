const path = require('path')
const fs = require('fs')
const pluginState = require('./state')

const { log } = require('./logs')
const { getCommandsRoot, writeCommandResult } = require('./paths')
const { runArchiveImport } = require('./library')
const { runTakeoverConsistency, scanTakeoverResidue } = require('./consistency')
const {
  writeTakeoverConsistencyDiagnostics,
  writeTakeoverResidueDiagnostics,
  writeAdoptDiagnostics,
  writeVniteSavePathDiagnostics
} = require('./diagnostics')
const { createTakeoverStats, adoptExistingVniteGames } = require('./adoption')
const { clearTakeoverProperties } = require('./detach')
const {
  getPerGameWrapperStatus,
  migrateSingleEntryToPerGameWrapper,
  upgradeSingleEntryPerGameWrapper,
  rollbackSingleEntryFromPerGameWrapper
} = require('./migration')
const { appendVniteSavePath, probeVniteSaveCapability } = require('./saves')

let inFlight = null
let pending = false
function triggerControlCommandsNow() {
  if (inFlight) { pending = true; return }
  inFlight = Promise.all([
    runControlCommandRequest().catch(async (error) => {
    await log('control_command_failed', { error: error.message })
  }),
  runSavePathCommandRequest().catch(async (error) => {
    await log('save_path_command_failed', { error: error.message })
  })]).finally(() => {
    inFlight = null
    if (pending && pluginState.controlCommandInterval) scheduleDebouncedControlCommands()
    pending = false
  })
}

function scheduleDebouncedControlCommands() {
  if (pluginState.controlCommandDebounce) {
    clearTimeout(pluginState.controlCommandDebounce)
  }
  pluginState.controlCommandDebounce = setTimeout(() => {
    pluginState.controlCommandDebounce = null
    triggerControlCommandsNow()
  }, 120)
  if (typeof pluginState.controlCommandDebounce.unref === 'function') {
    pluginState.controlCommandDebounce.unref()
  }
}

function scheduleControlCommands() {
  if (pluginState.controlCommandInterval || pluginState.controlCommandWatcher) {
    return
  }

  const commandsRoot = getCommandsRoot()
  try {
    fs.mkdirSync(commandsRoot, { recursive: true })
    const watcher = fs.watch(commandsRoot, { persistent: false }, (_eventType, filename) => {
      if (!filename || String(filename).endsWith('-request.json')) {
        scheduleDebouncedControlCommands()
      }
    })
    watcher.on('error', async (error) => {
      try { watcher.close() } catch { /* ignore */ }
      if (pluginState.controlCommandWatcher === watcher) {
        pluginState.controlCommandWatcher = null
      }
      await log('control_command_watcher_failed', { error: error.message })
    })
    pluginState.controlCommandWatcher = watcher
  } catch (error) {
    log('control_command_watcher_init_failed', { error: error.message }).catch(() => {})
  }

  // Immediate catch-up for any request written before activation, plus 30s fallback polling.
  scheduleDebouncedControlCommands()
  pluginState.controlCommandInterval = setInterval(() => {
    if (!pluginState.controlCommandWatcher) {
      clearInterval(pluginState.controlCommandInterval)
      pluginState.controlCommandInterval = null
      scheduleControlCommands()
    } else triggerControlCommandsNow()
  }, 30_000)
  if (typeof pluginState.controlCommandInterval.unref === 'function') {
    pluginState.controlCommandInterval.unref()
  }
}

function stopControlCommands() {
  if (pluginState.controlCommandDebounce) {
    clearTimeout(pluginState.controlCommandDebounce)
    pluginState.controlCommandDebounce = null
  }
  if (pluginState.controlCommandWatcher) {
    try { pluginState.controlCommandWatcher.close() } catch { /* ignore */ }
    pluginState.controlCommandWatcher = null
  }
  if (pluginState.controlCommandInterval) {
    clearInterval(pluginState.controlCommandInterval)
    pluginState.controlCommandInterval = null
  }
  pending = false
  return inFlight
}

function nextRequest(prefix) {
  const root = getCommandsRoot()
  const pattern = new RegExp('^' + prefix + '(-[a-f0-9]{32})?-request[.]json$', 'i')
  const queue = fs.readdirSync(root).filter(name => pattern.test(name)).sort()
  if (queue.length > 1) pending = true
  return path.join(root, queue[0] || prefix + '-request.json')
}

async function runControlCommandRequest() {
  if (pluginState.autoAdoptRunning || !pluginState.apiRef) {
    return
  }

  const restores = fs.readdirSync(getCommandsRoot()).filter(name => /^restore-plan(-[a-f0-9]{32})?-request[.]json$/i.test(name))
  if (restores.length) {
    const restorePath = path.join(getCommandsRoot(), restores[0])
    const resultPath = restorePath.replace(/-request[.]json$/, '-result.json')
    if (restores.length > 1) pending = true
    let request
    try {
      request = JSON.parse(fs.readFileSync(restorePath, 'utf8').replace(/^\uFEFF/, ''))
      const age = Date.now() - Date.parse(request.requested_utc)
      if (!Number.isFinite(age) || age < 0 || age > 60000) throw Error('请求已过期')
      const result = await require('./restore').restore(request)
      writeCommandResult(resultPath, { ...result, request_id: request.request_id })
    } catch (error) {
      writeCommandResult(resultPath, { request_id: request?.request_id, error: error.message })
    }
    fs.rmSync(restorePath, { force: true })
    return
  }

  const archiveRequestPath = nextRequest('archive-import')
  if (fs.existsSync(archiveRequestPath)) {
    const resultPath = path.join(getCommandsRoot(), 'archive-import-result.json')
    let request
    try {
      request = JSON.parse(fs.readFileSync(archiveRequestPath, 'utf8'))
      pluginState.autoAdoptRunning = true
      const result = await runArchiveImport(request)
      writeCommandResult(resultPath, { ...result, request_id: request.request_id, status: 'complete' })
      await log('archive_import_finished', { exit_code: result.exit_code, applied_count: result.vnite_result?.applied_count || 0 })
    } catch (error) {
      writeCommandResult(resultPath, { request_id: request?.request_id, status: 'error', success: false, error: error.message })
      await log('archive_import_failed', { error: error.message })
    } finally {
      pluginState.autoAdoptRunning = false
    }
    fs.rmSync(archiveRequestPath, { force: true })
    return
  }

  const consistencyRequestPath = nextRequest('takeover-consistency')
  if (fs.existsSync(consistencyRequestPath)) {
    let request = {}
    try {
      request = JSON.parse(fs.readFileSync(consistencyRequestPath, 'utf8'))
    } catch (error) {
      fs.rmSync(consistencyRequestPath, { force: true })
      await log('control_panel_takeover_consistency_request_invalid', { path: consistencyRequestPath, error: error.message })
      return
    }

    pluginState.autoAdoptRunning = true
    try {
      const apply = request.apply === true && request.dry_run !== true
      const result = await runTakeoverConsistency({ apply, payload: request })
      await pluginState.apiRef.PluginDB.setValue(apply ? 'lastTakeoverConsistencyRepair' : 'lastTakeoverConsistencyScan', { ...result, reason: 'control_panel_request' })
      writeTakeoverConsistencyDiagnostics(result, 'control_panel_request')
      await log('control_panel_takeover_consistency_success', {
        apply,
        status: result.status,
        scanned_count: result.stats?.scanned || 0,
        adopted_count: result.stats?.adopted_success || 0,
        failed_count: result.stats?.real_failures || 0
      })
    } catch (error) {
      const failure = {
        status: 'error',
        error: error.message,
        timestamp_utc: new Date().toISOString(),
        stats: createTakeoverStats(),
        rows: []
      }
      writeTakeoverConsistencyDiagnostics(failure, 'control_panel_request_failed')
      await log('control_panel_takeover_consistency_failed', { error: error.message })
    } finally {
      pluginState.autoAdoptRunning = false
    }
    fs.rmSync(consistencyRequestPath, { force: true })
    return
  }

  const clearRequestPath = nextRequest('clear-takeover')
  if (fs.existsSync(clearRequestPath)) {
    const clearResultPath = path.join(getCommandsRoot(), 'clear-takeover-result.json')
    let request = {}
    try {
      request = JSON.parse(fs.readFileSync(clearRequestPath, 'utf8'))
    } catch (error) {
      fs.rmSync(clearRequestPath, { force: true })
      await log('control_panel_clear_takeover_request_invalid', { path: clearRequestPath, error: error.message })
      return
    }

    pluginState.autoAdoptRunning = true
    try {
      const apply = request.apply !== false && request.dry_run !== true
      const result = apply
        ? await clearTakeoverProperties({ apply: true, payload: request })
        : { scan: await scanTakeoverResidue(request) }
      await pluginState.apiRef.PluginDB.setValue('lastClearTakeoverProperties', { ...result, reason: 'control_panel_request' })
      writeTakeoverResidueDiagnostics(result.scan || result, 'control_panel_request')
      writeCommandResult(clearResultPath, {
        request_id: request.request_id,
        requested_utc: request.requested_utc,
        success: (result.failed_count || 0) === 0,
        cleared_count: result.cleared_count || 0,
        failed_count: result.failed_count || 0,
        residue_count: result.scan?.residue_count || result.residue_count || 0,
        error: result.failed?.[0]?.error || null
      })
      await log('control_panel_clear_takeover_success', {
        apply,
        cleared_count: result.cleared_count || 0,
        residue_count: result.scan?.residue_count || result.residue_count || 0,
        readopted_count: result.readopt?.adopted_count || 0
      })
    } catch (error) {
      const failure = {
        status: 'error',
        error: error.message,
        timestamp_utc: new Date().toISOString(),
        residues: []
      }
      writeTakeoverResidueDiagnostics(failure, 'control_panel_request_failed')
      writeCommandResult(clearResultPath, { request_id: request.request_id, requested_utc: request.requested_utc, success: false, error: error.message })
      await log('control_panel_clear_takeover_failed', { error: error.message })
    } finally {
      pluginState.autoAdoptRunning = false
    }
    fs.rmSync(clearRequestPath, { force: true })
    return
  }

  const perGameRequestPath = nextRequest('per-game-wrapper')
  if (fs.existsSync(perGameRequestPath)) {
    const perGameResultPath = perGameRequestPath.replace(/-request[.]json$/i, '-result.json')
    let request = {}
    try {
      const payload = fs.readFileSync(perGameRequestPath, 'utf8')
      // Claim before dispatch. If the panel withdrew the request, never run it.
      fs.unlinkSync(perGameRequestPath)
      request = JSON.parse(payload)
      if (!request || typeof request !== 'object') throw Error('Invalid wrapper request')
    } catch (error) {
      if (error.code === 'ENOENT') return
      writeCommandResult(perGameResultPath, { ok: false, success: false, error: error.message })
      await log('control_panel_per_game_wrapper_request_invalid', { path: perGameRequestPath, error: error.message })
      return
    }

    pluginState.autoAdoptRunning = true
    try {
      const age = Date.now() - Date.parse(request.requested_utc)
      if (!Number.isFinite(age) || age < 0 || age > 60000) {
        throw Object.assign(Error('请求已过期或时间无效'), { code: 'request_expired' })
      }
      const action = String(request.action || '').trim().toLowerCase()
      let result
      if (action === 'upgrade-runtime') {
        result = await require('./migration').upgradeSharedRuntime(request)
      } else if (action === 'status') {
        result = await getPerGameWrapperStatus(request)
      } else if (action === 'migrate') {
        result = await migrateSingleEntryToPerGameWrapper(request)
      } else if (action === 'upgrade') {
        result = await upgradeSingleEntryPerGameWrapper(request)
      } else if (action === 'rollback') {
        result = await rollbackSingleEntryFromPerGameWrapper(request)
      } else {
        throw new Error(`Unsupported per-game-wrapper action: ${request.action || '<empty>'}`)
      }
      writeCommandResult(perGameResultPath, {
        request_id: request.request_id || null,
        action,
        success: true,
        ...result
      })
      await log('control_panel_per_game_wrapper_success', {
        action,
        game_id: result?.game_id || request.game_id || '',
        status: result?.status || (result?.ok ? 'ok' : '')
      })
    } catch (error) {
      writeCommandResult(perGameResultPath, {
        request_id: request.request_id || null,
        action: request.action || '',
        ok: false,
        success: false,
        error: error.message,
        code: error.code || null
      })
      await log('control_panel_per_game_wrapper_failed', {
        action: request.action || '',
        game_id: request.game_id || '',
        error: error.message
      })
    } finally {
      pluginState.autoAdoptRunning = false
    }
    return
  }

  const requestPath = nextRequest('adopt-existing')
  if (!fs.existsSync(requestPath)) {
    return
  }

  let request = {}
  try {
    request = JSON.parse(fs.readFileSync(requestPath, 'utf8'))
  } catch (error) {
    fs.rmSync(requestPath, { force: true })
    await log('control_panel_adopt_existing_request_invalid', { path: requestPath, error: error.message })
    return
  }

  pluginState.autoAdoptRunning = true
  try {
    const maxCount = Number(request.max_count || request.maxCount || 50)
    const result = await adoptExistingVniteGames({
      apply: true,
      payload: { ...request, max_count: Math.max(1, Number.isFinite(maxCount) ? maxCount : 50) }
    })
    await pluginState.apiRef.PluginDB.setValue('lastAdoptExistingApply', { ...result, reason: 'control_panel_request' })
    writeAdoptDiagnostics(result, 'control_panel_request')
    await log('control_panel_adopt_existing_success', {
      adopted_count: result.adopted_count,
      candidate_count: result.candidate_count,
      remaining_count: result.remaining_count,
      skipped_count: result.skipped?.length || 0
    })
  } catch (error) {
    writeAdoptDiagnostics({
      status: 'error',
      error: error.message,
      adopted_count: 0,
      candidate_count: 0,
      remaining_count: 0,
      candidates: [],
      skipped: []
    }, 'control_panel_request_failed')
    await log('control_panel_adopt_existing_failed', { error: error.message })
  } finally {
    pluginState.autoAdoptRunning = false
  }
  fs.rmSync(requestPath, { force: true })
}

async function runSavePathCommandRequest() {
  if (pluginState.savePathCommandRunning || !pluginState.apiRef) {
    return
  }

  const root = getCommandsRoot()
  const queue = fs.readdirSync(root).filter(name => /^set-save-path(-[a-f0-9]{32})?-request[.]json$/i.test(name))
  if (!queue.length) return
  for (const name of queue) {
    await processSavePath(path.join(root, name))
  }
}

async function processSavePath(requestPath) {

  let request = {}
  try {
    request = JSON.parse(fs.readFileSync(requestPath, 'utf8'))
  } catch (error) {
    fs.rmSync(requestPath, { force: true })
    await log('save_path_command_request_invalid', { path: requestPath, error: error.message })
    return
  }

  pluginState.savePathCommandRunning = true
  try {
    const result = await appendVniteSavePath(request)
    await pluginState.apiRef.PluginDB.setValue('lastSavePathAppend', result)
    const capability = await probeVniteSaveCapability()
    await pluginState.apiRef.PluginDB.setValue('lastVniteSaveCapability', capability)
    writeVniteSavePathDiagnostics(capability)
    await log('control_panel_save_path_append_success', result)
    fs.rmSync(requestPath, { force: true })
  } catch (error) {
    await pluginState.apiRef.PluginDB.setValue('lastSavePathAppend', {
      success: false,
      error: error.message,
      timestamp_utc: new Date().toISOString()
    })
    await log('control_panel_save_path_append_failed', { error: error.message })
  } finally {
    pluginState.savePathCommandRunning = false
  }
}

module.exports = { scheduleControlCommands, stopControlCommands }
