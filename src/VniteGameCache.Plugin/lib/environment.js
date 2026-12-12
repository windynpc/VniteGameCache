const path = require('path')
const fs = require('fs')
const crypto = require('crypto')
const pluginState = require('./state')

const { getWrapperLauncherPath } = require('./takeover-evidence')
const { getLocalAppDataRoot } = require('./paths')
const { createTakeoverStats } = require('./adoption')

async function buildTakeoverEnvironmentSnapshot() {
  const issues = []
  let wrapperPath = ''
  try {
    wrapperPath = await getWrapperLauncherPath()
  } catch (error) {
    issues.push(`Wrapper path unavailable: ${error.message}`)
  }

  const settingsPath = path.join(getLocalAppDataRoot(), 'config', 'settings.json')
  const databasePath = path.join(getLocalAppDataRoot(), 'data', 'vnite-game-cache.db')
  const wrapperDirectory = wrapperPath ? path.dirname(wrapperPath) : ''
  const wrapperExists = Boolean(wrapperPath && fs.existsSync(wrapperPath))
  const settingsExists = fs.existsSync(settingsPath)
  const databaseExists = fs.existsSync(databasePath)
  if (!wrapperExists) issues.push('Wrapper 不存在或未配置')
  if (!settingsExists) issues.push('settings.json 不存在')
  if (!databaseExists) issues.push('SQLite 数据库不存在')

  return {
    ok: issues.length === 0,
    issues,
    wrapper_path: wrapperPath,
    wrapper_directory: wrapperDirectory,
    wrapper_exists: wrapperExists,
    wrapper_hash_sha256: wrapperExists ? sha256File(wrapperPath) : '',
    wrapper_version: readPackageVersion(),
    settings_path: settingsPath,
    settings_exists: settingsExists,
    database_path: databasePath,
    database_exists: databaseExists,
    plugin_db_path: 'runtime:Vnite PluginDB',
    plugin_db_available: Boolean(pluginState.apiRef?.PluginDB),
    checked_utc: new Date().toISOString()
  }
}

function sha256File(filePath) {
  try {
    return crypto.createHash('sha256').update(fs.readFileSync(filePath)).digest('hex')
  } catch {
    return ''
  }
}

function readPackageVersion() {
  try {
    const manifestPath = path.join(path.dirname(__dirname), 'package.json')
    if (!fs.existsSync(manifestPath)) return ''
    return JSON.parse(fs.readFileSync(manifestPath, 'utf8')).version || ''
  } catch {
    return ''
  }
}

function mergeTakeoverStats(adoptStats, residue, shortcutMigration) {
  const stats = { ...createTakeoverStats(), ...(adoptStats || {}) }
  stats.takeover_residue = Math.max(stats.takeover_residue || 0, residue.residue_count || 0)
  stats.shortcut_creation_failed = Math.max(stats.shortcut_creation_failed || 0, (adoptStats?.shortcut_creation_failed || 0))
  stats.launch_routes_checked += shortcutMigration?.scanned || 0
  stats.launch_routes_resolved += shortcutMigration?.verified || 0
  stats.launch_routes_unresolved += (shortcutMigration?.malformed || 0) + (shortcutMigration?.failed || 0)
  stats.legacy_arguments_detected += (shortcutMigration?.legacy_single_quoted || 0) + (shortcutMigration?.legacy_double_quoted || 0)
  stats.malformed_arguments += shortcutMigration?.malformed || 0
  stats.migrated_shortcuts += shortcutMigration?.rebuilt || 0
  stats.migration_failures += shortcutMigration?.failed || 0
  return stats
}

function mapAdoptSkipToConsistencyStatus(reason) {
  if (reason === 'takeover_residue') return 'TakeoverResidue'
  if (reason === 'missing_source_root' || reason === 'outside_adopt_roots') return 'MappingMissing'
  if (reason === 'ambiguous_executable_candidates' || reason === 'low_confidence_executable_candidate') return 'ExecutableConfirmationRequired'
  return 'RebindRequired'
}

module.exports = {
  buildTakeoverEnvironmentSnapshot,
  mergeTakeoverStats,
  mapAdoptSkipToConsistencyStatus
}
