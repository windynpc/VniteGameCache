const { spawn } = require('child_process')
const path = require('path')
const fs = require('fs')
const pluginState = require('./state')

const { normalizeLaunchMode } = require('./settings')
const { resolveExecutable, buildWrapperArgs } = require('./launcher')
const { getLocalAppDataRoot, mbToBytes } = require('./paths')

async function buildLibraryArgs(payload) {
  await syncSharedSettings(pluginState.apiRef)
  const libraryRoot = payload.library_root || (await pluginState.apiRef.PluginDB.getValue('libraryRoot', ''))
  const cacheRoot = payload.cache_root || (await pluginState.apiRef.PluginDB.getValue('defaultCacheRoot', ''))
  const launchMode = normalizeLaunchMode(payload.launch_mode || (await pluginState.apiRef.PluginDB.getValue('defaultLaunchMode', 'Direct')))
  const mtoolPath = payload.mtool_path || (await pluginState.apiRef.PluginDB.getValue('mtoolExecutablePath', ''))
  const scanDepth = payload.scan_depth || (await pluginState.apiRef.PluginDB.getValue('libraryScanDepth', 3)) || 3
  if (!libraryRoot) throw new Error('NAS Library Root is not configured')
  if (!cacheRoot) throw new Error('Default Cache Root is not configured')

  const args = ['--library-root', libraryRoot, '--cache-root', cacheRoot, '--launch-mode', launchMode, '--scan-depth', String(scanDepth)]
  const dbPath = payload.db_path || process.env.VGC_DB_PATH
  if (dbPath) args.push('--db-path', dbPath)
  if (mtoolPath) args.push('--mtool-path', mtoolPath)
  return args
}

async function runAgentJson(command, args) {
  await syncSharedSettings(pluginState.apiRef)
  const agentPath = (await pluginState.apiRef.PluginDB.getValue('agentStubPath', '')) || process.env.VGC_AGENT_PATH
  if (!agentPath) throw new Error('Agent Path is not configured')
  const child = spawn(resolveExecutable(agentPath), buildWrapperArgs(agentPath, [command, ...args]), {
    windowsHide: true,
    stdio: ['ignore', 'pipe', 'pipe']
  })
  const stdout = []
  const stderr = []
  child.stdout.on('data', (data) => stdout.push(data.toString('utf8')))
  child.stderr.on('data', (data) => stderr.push(data.toString('utf8')))
  const exitCode = await new Promise((resolve, reject) => {
    child.on('error', reject)
    child.on('exit', (code) => resolve(code))
  })
  const output = stdout.join('').trim().split(/\r?\n/).filter(Boolean).at(-1)
  return {
    exit_code: exitCode,
    stdout: stdout.join(''),
    stderr: stderr.join(''),
    result: output ? JSON.parse(output) : null,
    timestamp_utc: new Date().toISOString()
  }
}

async function syncSharedSettings(api) {
  if (!api || !api.PluginDB) return
  const root = getLocalAppDataRoot()
  const configRoot = path.join(root, 'config')
  const settingsPath = path.join(configRoot, 'settings.json')
  const numberValue = async (key, fallback) => {
    const value = Number(await api.PluginDB.getValue(key, fallback))
    return Number.isFinite(value) ? value : fallback
  }
  const boolValue = async (key, fallback) => {
    const value = await api.PluginDB.getValue(key, fallback)
    return typeof value === 'boolean' ? value : fallback
  }
  const stringValue = async (key, fallback = '') => {
    const value = await api.PluginDB.getValue(key, fallback)
    return typeof value === 'string' ? value : fallback
  }
  const minimumFreeSpaceMb = await numberValue('minimumFreeSpaceMb', 10240)
  const cacheMaxTotalMb = await numberValue('cacheMaxTotalMb', 0)
  let existingDefaultLaunchPolicy = null
  try {
    if (fs.existsSync(settingsPath)) {
      const existing = JSON.parse(fs.readFileSync(settingsPath, 'utf8'))
      const candidate = typeof existing?.default_launch_policy === 'string' ? existing.default_launch_policy.trim() : ''
      if (candidate === 'FastLaunch' || candidate === 'OfflineLaunch' || candidate === 'StrictLaunch') {
        existingDefaultLaunchPolicy = candidate
      }
    }
  } catch {
  }
  const settings = {
    schema_version: 1,
    database_path: process.env.VGC_DB_PATH || '',
    default_cache_root: await stringValue('defaultCacheRoot'),
    default_save_backup_root: await stringValue('defaultSaveBackupRoot'),
    minimum_free_space_bytes: mbToBytes(minimumFreeSpaceMb),
    cache_max_total_bytes: mbToBytes(cacheMaxTotalMb),
    quarantine_retention_days: await numberValue('quarantineRetentionDays', 30),
    protect_config_files: await boolValue('protectConfigFiles', false),
    log_root: path.join(root, 'logs'),
    commands_root: path.join(root, 'commands'),
    default_launch_mode: normalizeLaunchMode(await stringValue('defaultLaunchMode', 'Direct')),
    ...(existingDefaultLaunchPolicy ? { default_launch_policy: existingDefaultLaunchPolicy } : {}),
    mtool_executable_path: await stringValue('mtoolExecutablePath'),
    updated_utc: new Date().toISOString()
  }
  fs.mkdirSync(configRoot, { recursive: true })
  const tempPath = `${settingsPath}.${process.pid}.tmp`
  fs.writeFileSync(tempPath, JSON.stringify(settings, null, 2), 'utf8')
  fs.renameSync(tempPath, settingsPath)
  await api.PluginDB.setValue('lastSharedSettingsPath', settingsPath)
}

async function buildPhase6Args(command, payload) {
  const args = []
  const dbPath = payload.db_path || process.env.VGC_DB_PATH
  if (dbPath) args.push('--db-path', dbPath)
  const push = (name, value) => {
    if (value !== undefined && value !== null && value !== '') args.push(name, String(value))
  }
  const flag = (name, enabled) => {
    if (enabled) args.push(name)
  }
  push('--game-id', payload.game_id)
  push('--profile-id', payload.profile_id || payload.save_profile_id)
  push('--backup-id', payload.backup_id)
  push('--quarantine-id', payload.quarantine_id)
  push('--display-name', payload.display_name)
  push('--source-type', payload.source_type)
  push('--path-template', payload.path_template)
  push('--backup-root', payload.backup_root)
  push('--output', payload.output)
  push('--input', payload.input)
  push('--reason', payload.reason)
  push('--max-items', payload.max_items)
  push('--quarantine-retention-days', payload.quarantine_retention_days)
  const configuredCacheMaxMb = await pluginState.apiRef.PluginDB.getValue('cacheMaxTotalMb', 0)
  const configuredMinimumFreeMb = await pluginState.apiRef.PluginDB.getValue('minimumFreeSpaceMb', 10240)
  const maxTotalBytes = payload.max_total_cache_bytes ?? mbToBytes(payload.max_total_cache_mb ?? configuredCacheMaxMb)
  const minimumFreeBytes = payload.minimum_free_space_bytes ?? mbToBytes(payload.minimum_free_space_mb ?? configuredMinimumFreeMb)
  push('--max-total-cache-bytes', maxTotalBytes)
  push('--minimum-free-space-bytes', minimumFreeBytes)
  flag('--primary', payload.primary || payload.is_primary)
  flag('--backup-saves', payload.backup_saves)
  flag('--keep-user-data', payload.keep_user_data)
  flag('--force', payload.force)
  return args
}

module.exports = { syncSharedSettings, runAgentJson, buildLibraryArgs, buildPhase6Args }
