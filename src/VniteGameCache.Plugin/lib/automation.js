const fs = require('fs')
const path = require('path')
const pluginState = require('./state')

const { log } = require('./logs')
const { isMaintenanceModeEnabled } = require('./settings')
const { runAgentJson, buildPhase6Args } = require('./agent')
const { runArchiveImport } = require('./library')
const { getCommandsRoot } = require('./paths')
const { pluginId, eventSubscriptions } = require('./state')
const { getExistingAdoptRoots } = require('./source-roots')
const { adoptExistingVniteGames } = require('./adoption')
const { writeAdoptDiagnostics } = require('./diagnostics')

function scheduleAutoAdoptExisting() {
  if (pluginState.autoAdoptInterval || pluginState.autoAdoptStartupTimeout) {
    return
  }

  pluginState.autoAdoptStartupTimeout = setTimeout(() => {
    pluginState.autoAdoptStartupTimeout = null
    runAutoAdoptExisting('startup_reconcile_15s')
  }, 15_000)
  pluginState.autoAdoptInterval = setInterval(() => {
    runAutoAdoptExisting('periodic_reconcile_15m')
  }, 15 * 60_000)
}

function scheduleAutoArchiveDiscovery() {
  if (pluginState.autoArchiveInterval || pluginState.autoArchiveStartupTimeout) return
  pluginState.autoArchiveStartupTimeout = setTimeout(() => {
    pluginState.autoArchiveStartupTimeout = null
    runAutoArchiveDiscovery().catch((error) => log('archive_discovery_failed', { error: error.message }))
  }, 30_000)
  pluginState.autoArchiveInterval = setInterval(() => {
    runAutoArchiveDiscovery().catch((error) => log('archive_discovery_failed', { error: error.message }))
  }, 15 * 60_000)
}

function archiveDiscoveryCandidates(root, checkpoint, limit = 20) {
  const entries = fs.readdirSync(root, { withFileTypes: true })
  const candidates = []
  for (const entry of entries) {
    if (!entry.isFile() || !/\.(zip|7z|rar)$/i.test(entry.name) || /\.part\d+\.rar$/i.test(entry.name)) continue
    const archivePath = path.join(root, entry.name)
    const stat = fs.statSync(archivePath)
    const signature = `${stat.size}:${stat.mtimeMs}`
    if (checkpoint[archivePath] === signature) continue
    candidates.push({ archivePath, signature })
  }
  return candidates.sort((a, b) => a.archivePath.localeCompare(b.archivePath)).slice(0, limit)
}

function isAutomaticArchiveExecutable(candidate) {
  const name = path.basename(String(candidate || '').replace(/\\/g, '/'))
  return /\.exe$/i.test(name) && !/(?:^|[._ -])(setup|install|uninstall|update|config|launcher|卸载|安装|配置)(?:[._ -]|$)/i.test(name)
}

async function runAutoArchiveDiscovery() {
  if (pluginState.autoAdoptRunning || !pluginState.apiRef || isMaintenanceModeEnabled() ||
      await pluginState.apiRef.PluginDB.getValue('restorePaused', false) ||
      !(await pluginState.apiRef.PluginDB.getValue('autoDiscoverArchives', false))) return
  const root = String(await pluginState.apiRef.PluginDB.getValue('libraryRoot', '') || '').trim()
  if (!root || !fs.existsSync(root)) return
  const cacheRoot = String(await pluginState.apiRef.PluginDB.getValue('defaultCacheRoot', '') || '').trim()
  if (!cacheRoot) return

  pluginState.autoAdoptRunning = true
  try {
    const checkpoint = await pluginState.apiRef.PluginDB.getValue('archiveDiscoveryCheckpoint', {}) || {}
    const found = archiveDiscoveryCandidates(root, checkpoint)
    const results = []
    for (const candidate of found) {
      const existingId = await pluginState.apiRef.PluginDB.getValue(`vniteGameId:${candidate.archivePath}`, '')
      if (existingId) {
        if (checkpoint[candidate.archivePath] && checkpoint[candidate.archivePath] !== candidate.signature) {
          results.push({ archive_path: candidate.archivePath, status: 'source_changed_needs_review' })
        }
        checkpoint[candidate.archivePath] = candidate.signature
        continue
      }
      const preview = await runAgentJson('archive-preview', ['--archive-path', candidate.archivePath])
      const candidates = preview.result?.executable_candidates || []
      if (preview.exit_code !== 0 || !preview.result?.supported || candidates.length !== 1 ||
          !isAutomaticArchiveExecutable(candidates[0])) {
        results.push({ archive_path: candidate.archivePath, status: 'needs_confirmation', executable_candidates: candidates })
        checkpoint[candidate.archivePath] = candidate.signature
        continue
      }
      const imported = await runArchiveImport({
        archive_path: candidate.archivePath,
        executable_relative_path: candidates[0],
        cache_root: cacheRoot,
        display_name: path.parse(candidate.archivePath).name
      })
      const applied = imported.exit_code === 0 && imported.vnite_result?.applied_count === 1
      results.push({ archive_path: candidate.archivePath, status: applied ? 'imported' : 'failed', error: imported.result?.error || imported.vnite_result?.reason || '' })
      if (applied) checkpoint[candidate.archivePath] = candidate.signature
    }
    await pluginState.apiRef.PluginDB.setValue('archiveDiscoveryCheckpoint', checkpoint)
    if (results.length) {
      const previous = await pluginState.apiRef.PluginDB.getValue('lastArchiveDiscovery', null)
      const retained = new Map((previous?.root === root ? previous.results || [] : [])
        .map((item) => [item.archive_path, item]))
      for (const item of results) retained.set(item.archive_path, item)
      const report = { root, results: [...retained.values()].slice(-200), timestamp_utc: new Date().toISOString() }
      await pluginState.apiRef.PluginDB.setValue('lastArchiveDiscovery', report)
      fs.mkdirSync(getCommandsRoot(), { recursive: true })
      fs.writeFileSync(path.join(getCommandsRoot(), 'archive-discovery-result.json'), JSON.stringify(report, null, 2), 'utf8')
      await log('archive_discovery_finished', { root, results })
    }
  } finally {
    pluginState.autoAdoptRunning = false
  }
}

function registerAutoAdoptEventAccelerators(api) {
  const eventBus = api?.eventBus
  if (!eventBus || typeof eventBus.on !== 'function') {
    log('auto_adopt_event_accelerator_unavailable', { reason: 'eventBus.on is unavailable' })
    return
  }

  const onGameAdded = (...args) => {
    const meta = args[1] || args[0] || {}
    if (meta?.source === pluginId || meta?.dataSource === pluginId) {
      return
    }
    scheduleAutoAdoptFromEvent('event_game_added')
  }

  const onGameLaunched = (...args) => {
    const meta = args[1] || args[0] || {}
    if (meta?.source === pluginId || meta?.dataSource === pluginId) {
      return
    }
    scheduleAutoAdoptFromEvent('event_game_launched')
  }

  eventBus.on('game:added', onGameAdded)
  eventBus.on('game:launched', onGameLaunched)
  eventSubscriptions.push(['game:added', onGameAdded])
  eventSubscriptions.push(['game:launched', onGameLaunched])
  log('auto_adopt_event_accelerator_registered', { events: ['game:added', 'game:launched'] })
}

function unregisterAutoAdoptEventAccelerators(api) {
  const eventBus = api?.eventBus
  while (eventSubscriptions.length > 0) {
    const [eventName, handler] = eventSubscriptions.pop()
    try {
      if (eventBus && typeof eventBus.off === 'function') {
        eventBus.off(eventName, handler)
      } else if (eventBus && typeof eventBus.removeListener === 'function') {
        eventBus.removeListener(eventName, handler)
      }
    } catch (error) {
      log('auto_adopt_event_accelerator_unsubscribe_failed', { event_name: eventName, error: error.message })
    }
  }
}

function scheduleAutoAdoptFromEvent(reason) {
  if (pluginState.autoAdoptEventTimeout || pluginState.autoAdoptRunning || !pluginState.apiRef) {
    return
  }

  pluginState.autoAdoptEventTimeout = setTimeout(() => {
    pluginState.autoAdoptEventTimeout = null
    runAutoAdoptExisting(reason)
  }, 5_000)
}

async function runAutoAdoptExisting(reason) {
  if (pluginState.autoAdoptRunning || !pluginState.apiRef) {
    return
  }

  pluginState.autoAdoptRunning = true
  try {
    if (isMaintenanceModeEnabled() || await pluginState.apiRef.PluginDB.getValue('restorePaused', false)) {
      await log('auto_adopt_existing_skipped', { reason, maintenance_mode: true })
      return
    }

    const enabled = await pluginState.apiRef.PluginDB.getValue('autoAdoptExistingOnActivate', false)
    if (!enabled) {
      await log('auto_adopt_existing_skipped', { reason, auto_adopt_existing: false })
      return
    }

    const roots = await getExistingAdoptRoots({})
    if (roots.length === 0) {
      await log('auto_adopt_existing_skipped', { reason, auto_adopt_existing: true, root_count: 0 })
      return
    }

    const configuredBatchSize = Number(await pluginState.apiRef.PluginDB.getValue('autoAdoptBatchSize', 25))
    const batchSize = Number.isFinite(configuredBatchSize)
      ? Math.min(100, Math.max(1, Math.trunc(configuredBatchSize)))
      : 25
    const result = await adoptExistingVniteGames({
      apply: true,
      payload: { max_count: Math.max(1, batchSize), roots }
    })
    await pluginState.apiRef.PluginDB.setValue('lastAdoptExistingApply', { ...result, reason })
    writeAdoptDiagnostics(result, reason)
    await log('auto_adopt_existing_success', {
      reason,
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
    }, `${reason}_failed`)
    await log('auto_adopt_existing_failed', { reason, error: error.message })
  } finally {
    pluginState.autoAdoptRunning = false
  }
}

function scheduleAutoCacheCleanup() {
  if (pluginState.autoCleanupInterval) {
    return
  }

  pluginState.autoCleanupStartupTimeout = setTimeout(() => {
    pluginState.autoCleanupStartupTimeout = null
    runAutoCacheCleanup('startup_delayed_120s')
  }, 120_000)
  pluginState.autoCleanupInterval = setInterval(() => {
    runAutoCacheCleanup('periodic')
  }, 15 * 60_000)
}

async function runAutoCacheCleanup(reason) {
  if (pluginState.autoCleanupRunning || !pluginState.apiRef || isMaintenanceModeEnabled()) {
    return
  }

  const enabled = await pluginState.apiRef.PluginDB.getValue('autoCleanupOnThreshold', false)
  const cacheMaxTotalMb = Number(await pluginState.apiRef.PluginDB.getValue('cacheMaxTotalMb', 0))
  const minimumFreeSpaceMb = Number(await pluginState.apiRef.PluginDB.getValue('minimumFreeSpaceMb', 10240))
  if (!enabled ||
      ((!Number.isFinite(cacheMaxTotalMb) || cacheMaxTotalMb <= 0) &&
       (!Number.isFinite(minimumFreeSpaceMb) || minimumFreeSpaceMb <= 0))) {
    return
  }

  pluginState.autoCleanupRunning = true
  try {
    const maxItems = Math.max(1, Number(await pluginState.apiRef.PluginDB.getValue('autoCleanupMaxItemsPerRun', 2)) || 2)
    const apply = await runAgentJson('cache-lru-apply', await buildPhase6Args('cache-lru-apply', {
      max_items: maxItems,
      reason
    }))
    const result = apply.result?.result || {}
    const summary = {
      reason,
      enabled,
      cache_max_total_mb: cacheMaxTotalMb,
      minimum_free_space_mb: minimumFreeSpaceMb,
      status: result.status || apply.exit_code,
      candidate_count: Array.isArray(result.candidates) ? result.candidates.length : 0,
      cleared_count: Array.isArray(result.deleted) ? result.deleted.length : 0,
      failed_count: Array.isArray(result.skipped_or_failed) ? result.skipped_or_failed.length : 0,
      permanently_deleted_mb: Math.round((Number(result.permanently_deleted_bytes) || 0) / 1024 / 1024),
      actual_free_space_increase_mb: Math.round((Number(result.actual_free_space_increase_bytes) || 0) / 1024 / 1024),
      protected_user_data_mb: Math.round((Number(result.protected_user_data_bytes) || 0) / 1024 / 1024),
      staging_directories_deleted: Number(result.staging_directories_deleted) || 0,
      staging_bytes_deleted: Number(result.staging_bytes_deleted) || 0,
      staging_cleanup_errors: result.staging_cleanup_errors || [],
      deleted: result.deleted || [],
      skipped_or_failed: result.skipped_or_failed || [],
      timestamp_utc: new Date().toISOString()
    }
    await pluginState.apiRef.PluginDB.setValue('lastAutoCacheCleanup', summary)
    await log('auto_cache_cleanup_finished', summary)
  } catch (error) {
    const summary = { reason, error: error.message, timestamp_utc: new Date().toISOString() }
    await pluginState.apiRef.PluginDB.setValue('lastAutoCacheCleanup', summary)
    await log('auto_cache_cleanup_failed', summary)
  } finally {
    pluginState.autoCleanupRunning = false
  }
}

module.exports = {
  scheduleAutoAdoptExisting,
  registerAutoAdoptEventAccelerators,
  scheduleAutoCacheCleanup,
  scheduleAutoArchiveDiscovery,
  unregisterAutoAdoptEventAccelerators,
  archiveDiscoveryCandidates,
  isAutomaticArchiveExecutable
}
