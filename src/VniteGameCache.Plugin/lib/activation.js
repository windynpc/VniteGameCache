const pluginState = require('./state')

const { log } = require('./logs')
const {
  pluginId,
  deferredUpgradeTimers,
  activeRunningGameIds,
  pendingRuntimeRecovery
} = require('./state')
const { syncSharedSettings, runAgentJson, buildLibraryArgs, buildPhase6Args } = require('./agent')
const { registerToolboxShortcuts, registerManagedLauncherPreset } = require('./toolbox')
const { isMaintenanceModeEnabled } = require('./settings')
const { migrateLaunchRoutes, adoptExistingVniteGames } = require('./adoption')
const { launchWrapper } = require('./launcher')
const { tryApplyVniteEntries, runArchiveImport, getRendererDiagnostics } = require('./library')
const { restoreLaunchRoutes, scanTakeoverResidue, runTakeoverConsistency } = require('./consistency')
const {
  writeAdoptDiagnostics,
  writeTakeoverResidueDiagnostics,
  writeTakeoverConsistencyDiagnostics,
  writeVniteSavePathDiagnostics
} = require('./diagnostics')
const { clearTakeoverProperties } = require('./detach')
const { probeVniteSaveCapability } = require('./saves')
const {
  getPerGameWrapperStatus,
  migrateSingleEntryToPerGameWrapper,
  upgradeSingleEntryPerGameWrapper,
  rollbackSingleEntryFromPerGameWrapper
} = require('./migration')
const {
  registerPerGameWrapperLifecycleListeners,
  listRuntimeSessions,
  scheduleRuntimeRecovery,
  unregisterPerGameWrapperLifecycleListeners
} = require('./game-events')
const { processPendingPerGameWrapperUpgrades } = require('./upgrades')
const { getExistingAdoptRoots } = require('./source-roots')
const {
  scheduleAutoAdoptExisting,
  registerAutoAdoptEventAccelerators,
  scheduleAutoCacheCleanup,
  scheduleAutoArchiveDiscovery,
  unregisterAutoAdoptEventAccelerators
} = require('./automation')
const { scheduleControlCommands, stopControlCommands } = require('./commands')

async function activate(api) {
  pluginState.apiRef = api
  await log('activate', { plugin_id: pluginId })
  await api.PluginDB.setValue('lastActivationUtc', new Date().toISOString())
  await syncSharedSettings(api)
  await registerToolboxShortcuts(api)
  await registerManagedLauncherPreset(api)
  if (isMaintenanceModeEnabled() || await api.PluginDB.getValue('restorePaused', false)) {
    await log('maintenance_mode_active', { reason: 'auto launch-route migration skipped' })
  } else {
    migrateLaunchRoutes({ apply: true })
      .then(async (result) => {
        await api.PluginDB.setValue('lastLaunchRouteAutoApply', result)
        await log('launch_route_auto_apply', { migrated_count: result.migrated_count, candidate_count: result.candidate_count })
      })
      .catch(async (error) => {
        await log('launch_route_auto_apply_failed', { message: error.message })
      })
  }

  api.ipc.handle('vgc:test-launch', async (_event, payload) => {
    const result = await launchWrapper(payload || {})
    await api.PluginDB.setValue('lastLaunchResult', result)
    return result
  })

  api.ipc.handle('vgc:get-last-result', async () => {
    return await api.PluginDB.getValue('lastLaunchResult', null)
  })

  api.ipc.handle('vgc:library-dry-run', async (_event, payload) => {
    const result = await runAgentJson('library-dry-run', await buildLibraryArgs(payload || {}))
    await api.PluginDB.setValue('lastLibraryDryRun', result)
    return result
  })

  api.ipc.handle('vgc:library-import', async (_event, payload) => {
    const args = await buildLibraryArgs(payload || {})
    const result = await runAgentJson('library-import', args)
    const vniteResult = await tryApplyVniteEntries(result)
    const combined = { ...result, vnite_result: vniteResult }
    await api.PluginDB.setValue('lastLibraryImport', combined)
    return combined
  })

  api.ipc.handle('vgc:archive-preview', async (_event, payload) => {
    const archivePath = String(payload?.archive_path || '').trim()
    if (!archivePath) throw new Error('Archive path is required')
    return await runAgentJson('archive-preview', ['--archive-path', archivePath])
  })

  api.ipc.handle('vgc:archive-import', async (_event, payload) => {
    return await runArchiveImport(payload)
  })

  api.ipc.handle('vgc:launch-route-dry-run', async () => {
    const result = await migrateLaunchRoutes({ apply: false })
    await api.PluginDB.setValue('lastLaunchRouteDryRun', result)
    return result
  })

  api.ipc.handle('vgc:launch-route-apply', async () => {
    const result = await migrateLaunchRoutes({ apply: true })
    await api.PluginDB.setValue('lastLaunchRouteApply', result)
    return result
  })

  api.ipc.handle('vgc:launch-route-restore', async (_event, request) => restoreLaunchRoutes(request))

  api.ipc.handle('vgc:adopt-existing-dry-run', async (_event, payload) => {
    const result = await adoptExistingVniteGames({ apply: false, payload: payload || {} })
    await api.PluginDB.setValue('lastAdoptExistingDryRun', result)
    writeAdoptDiagnostics(result, 'ipc_dry_run')
    return result
  })

  api.ipc.handle('vgc:adopt-existing-apply', async (_event, payload) => {
    const result = await adoptExistingVniteGames({ apply: true, payload: payload || {} })
    await api.PluginDB.setValue('lastAdoptExistingApply', result)
    writeAdoptDiagnostics(result, 'ipc_apply')
    return result
  })

  api.ipc.handle('vgc:takeover-residue-scan', async (_event, payload) => {
    const result = await scanTakeoverResidue(payload || {})
    await api.PluginDB.setValue('lastTakeoverResidueScan', result)
    writeTakeoverResidueDiagnostics(result, 'ipc_scan')
    return result
  })

  api.ipc.handle('vgc:takeover-consistency-scan', async (_event, payload) => {
    const result = await runTakeoverConsistency({ apply: false, payload: payload || {} })
    await api.PluginDB.setValue('lastTakeoverConsistencyScan', result)
    writeTakeoverConsistencyDiagnostics(result, 'ipc_scan')
    return result
  })

  api.ipc.handle('vgc:takeover-consistency-repair', async (_event, payload) => {
    const result = await runTakeoverConsistency({ apply: true, payload: payload || {} })
    await api.PluginDB.setValue('lastTakeoverConsistencyRepair', result)
    writeTakeoverConsistencyDiagnostics(result, 'ipc_repair')
    return result
  })

  api.ipc.handle('vgc:clear-takeover-properties', async (_event, payload) => {
    const result = await clearTakeoverProperties({ apply: true, payload: payload || {} })
    await api.PluginDB.setValue('lastClearTakeoverProperties', result)
    writeTakeoverResidueDiagnostics(result.scan || result, 'ipc_clear')
    return result
  })

  api.ipc.handle('vgc:renderer-diagnostics', async () => {
    const result = await getRendererDiagnostics()
    await api.PluginDB.setValue('lastRendererDiagnostics', result)
    return result
  })

  api.ipc.handle('vgc:vnite-save-capability', async () => {
    const result = await probeVniteSaveCapability()
    await api.PluginDB.setValue('lastVniteSaveCapability', result)
    return result
  })

  api.ipc.handle('vgc:mtool-validate', async (_event, payload) => {
    const mtoolPath = payload?.mtool_path || (await api.PluginDB.getValue('mtoolExecutablePath', ''))
    const result = await runAgentJson('mtool-validate', ['--mtool-path', mtoolPath || ''])
    await api.PluginDB.setValue('lastMToolValidation', result)
    return result
  })

  api.ipc.handle('vgc:per-game-wrapper-status', async (_event, payload) => {
    return await getPerGameWrapperStatus(payload || {})
  })

  api.ipc.handle('vgc:per-game-wrapper-migrate', async (_event, payload) => {
    return await migrateSingleEntryToPerGameWrapper(payload || {})
  })

  api.ipc.handle('vgc:shared-runtime-upgrade', (_event, payload) => require('./migration').upgradeSharedRuntime(payload))

  api.ipc.handle('vgc:per-game-wrapper-upgrade', async (_event, payload) => {
    return await upgradeSingleEntryPerGameWrapper(payload || {})
  })

  api.ipc.handle('vgc:per-game-wrapper-rollback', async (_event, payload) => {
    return await rollbackSingleEntryFromPerGameWrapper(payload || {})
  })

  registerPerGameWrapperLifecycleListeners(api)
  listRuntimeSessions().then((sessions) => {
    if (pluginState.apiRef !== api) return
    for (const session of sessions) scheduleRuntimeRecovery(session.game_id, [session])
  }).catch((error) => log('runtime_recovery_startup_failed', { error: error.message }))
  processPendingPerGameWrapperUpgrades().catch(async (error) => {
    await log('per_game_wrapper_pending_upgrade_startup_failed', { error: error.message })
  })

  for (const [channel, command] of Object.entries({
    'vgc:cache-lru-suggest': 'cache-lru-suggest',
    'vgc:cache-lru-apply': 'cache-lru-apply',
    'vgc:cache-quick-refresh': 'cache-quick-refresh',
    'vgc:cache-clean-rebuild': 'cache-clean-rebuild',
    'vgc:cache-clear': 'cache-clear',
    'vgc:quarantine-restore': 'quarantine-restore',
    'vgc:quarantine-clean-expired': 'quarantine-clean-expired',
    'vgc:save-profile-add': 'save-profile-add',
    'vgc:save-profile-list': 'save-profile-list',
    'vgc:save-profile-validate': 'save-profile-validate',
    'vgc:save-backup': 'save-backup',
    'vgc:save-export': 'save-export',
    'vgc:save-import': 'save-import',
    'vgc:save-restore': 'save-restore'
  })) {
    api.ipc.handle(channel, async (_event, payload) => {
      const result = await runAgentJson(command, await buildPhase6Args(command, payload || {}))
      await api.PluginDB.setValue(`last:${channel}`, result)
      return result
    })
  }

  const autoAdoptExisting = await api.PluginDB.getValue('autoAdoptExistingOnActivate', false)
  const hasAdoptRoots = (await getExistingAdoptRoots({})).length > 0
  if (autoAdoptExisting && hasAdoptRoots && !isMaintenanceModeEnabled()) {
    scheduleAutoAdoptExisting()
    registerAutoAdoptEventAccelerators(api)
  } else {
    await log('auto_adopt_existing_disabled', { auto_adopt_existing: autoAdoptExisting, has_adopt_roots: hasAdoptRoots, maintenance_mode: isMaintenanceModeEnabled() })
  }
  scheduleAutoCacheCleanup()
  scheduleControlCommands()
  scheduleAutoArchiveDiscovery()

  const autoRun = await api.PluginDB.getValue('autoRunValidationOnActivate', false)
  if (autoRun) {
    await api.PluginDB.setValue('autoRunValidationOnActivate', false)
    await log('auto_run_disabled_on_activate', { reason: 'daily-use-safety' })
  }

  probeVniteSaveCapability()
    .then(async (result) => {
      await api.PluginDB.setValue('lastVniteSaveCapability', result)
      await log('vnite_save_capability_probe', result)
      writeVniteSavePathDiagnostics(result)
    })
    .catch(async (error) => {
      await log('vnite_save_capability_probe_failed', { error: error.message })
    })
}

async function deactivate(api) {
  if (pluginState.autoArchiveInterval) {
    clearInterval(pluginState.autoArchiveInterval)
    pluginState.autoArchiveInterval = null
  }
  if (pluginState.autoArchiveStartupTimeout) {
    clearTimeout(pluginState.autoArchiveStartupTimeout)
    pluginState.autoArchiveStartupTimeout = null
  }
  if (pluginState.autoAdoptInterval) {
    clearInterval(pluginState.autoAdoptInterval)
    pluginState.autoAdoptInterval = null
  }
  if (pluginState.autoAdoptStartupTimeout) {
    clearTimeout(pluginState.autoAdoptStartupTimeout)
    pluginState.autoAdoptStartupTimeout = null
  }
  if (pluginState.autoAdoptEventTimeout) {
    clearTimeout(pluginState.autoAdoptEventTimeout)
    pluginState.autoAdoptEventTimeout = null
  }
  unregisterAutoAdoptEventAccelerators(api)
  unregisterPerGameWrapperLifecycleListeners(api)
  for (const timer of deferredUpgradeTimers.values()) {
    clearTimeout(timer)
  }
  deferredUpgradeTimers.clear()
  activeRunningGameIds.clear()
  for (const ticket of pendingRuntimeRecovery.values()) clearTimeout(ticket.timer)
  pendingRuntimeRecovery.clear()
  clearTimeout(pluginState.autoCleanupStartupTimeout)
  pluginState.autoCleanupStartupTimeout = null
  if (pluginState.autoCleanupInterval) {
    clearInterval(pluginState.autoCleanupInterval)
    pluginState.autoCleanupInterval = null
  }
  await stopControlCommands()
  if (api && api.ipc && typeof api.ipc.removeHandler === 'function') {
    api.ipc.removeHandler('vgc:test-launch')
    api.ipc.removeHandler('vgc:get-last-result')
    api.ipc.removeHandler('vgc:library-dry-run')
    api.ipc.removeHandler('vgc:library-import')
    api.ipc.removeHandler('vgc:archive-preview')
    api.ipc.removeHandler('vgc:archive-import')
    api.ipc.removeHandler('vgc:launch-route-dry-run')
    api.ipc.removeHandler('vgc:launch-route-apply')
    api.ipc.removeHandler('vgc:launch-route-restore')
    api.ipc.removeHandler('vgc:adopt-existing-dry-run')
    api.ipc.removeHandler('vgc:adopt-existing-apply')
    api.ipc.removeHandler('vgc:takeover-residue-scan')
    api.ipc.removeHandler('vgc:takeover-consistency-scan')
    api.ipc.removeHandler('vgc:takeover-consistency-repair')
    api.ipc.removeHandler('vgc:clear-takeover-properties')
    api.ipc.removeHandler('vgc:renderer-diagnostics')
    api.ipc.removeHandler('vgc:vnite-save-capability')
    api.ipc.removeHandler('vgc:mtool-validate')
    api.ipc.removeHandler('vgc:per-game-wrapper-status')
    api.ipc.removeHandler('vgc:per-game-wrapper-migrate')
    api.ipc.removeHandler('vgc:shared-runtime-upgrade')
    api.ipc.removeHandler('vgc:per-game-wrapper-upgrade')
    api.ipc.removeHandler('vgc:per-game-wrapper-rollback')
    for (const channel of [
      'vgc:cache-lru-suggest',
      'vgc:cache-lru-apply',
      'vgc:cache-quick-refresh',
      'vgc:cache-clean-rebuild',
      'vgc:cache-clear',
      'vgc:quarantine-restore',
      'vgc:quarantine-clean-expired',
      'vgc:save-profile-add',
      'vgc:save-profile-list',
      'vgc:save-profile-validate',
      'vgc:save-backup',
      'vgc:save-export',
      'vgc:save-import',
      'vgc:save-restore'
    ]) {
      api.ipc.removeHandler(channel)
    }
  }
  await log('deactivate', { plugin_id: pluginId })
  pluginState.apiRef = null
}

module.exports = { activate, deactivate }
