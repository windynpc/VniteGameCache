const fs = require('fs')
const { getPerGameWrapperPaths } = require('../per-game-wrapper-migration.js')
const path = require('path')

const { quotePowerShellArg, runHiddenProcess } = require('./shortcuts')
const { getPerGameWrappersRoot } = require('./wrapper-identity')
const { pathEquals } = require('./routes')
const { parseLaunchArguments } = require('./arguments')
const { readSqliteGameIdentityMap } = require('./takeover-evidence')

function resolveShortcutGameRecord(parsedGameId, sqlite) {
  if (!parsedGameId || !sqlite?.available) return null
  return sqlite.byGameId.get(parsedGameId.toLowerCase()) ||
    sqlite.byVniteGameId.get(parsedGameId.toLowerCase()) ||
    null
}

async function inspectVgcShortcut(shortcutPath, wrapperPath, gameId, sqliteMap = null) {
  const result = {
    exists: false,
    valid: false,
    status: 'ShortcutMissing',
    target_path: '',
    arguments: '',
    working_directory: '',
    parsed_game_id: '',
    resolved_game_id: ''
  }
  if (!shortcutPath || !shortcutPath.toLowerCase().endsWith('.lnk')) return result
  try {
    if (!fs.existsSync(shortcutPath)) return result
    result.exists = true
    result.status = 'ShortcutUnreadable'
    const script = [
      '$shell = New-Object -ComObject WScript.Shell',
      `$shortcut = $shell.CreateShortcut(${quotePowerShellArg(shortcutPath)})`,
      '[pscustomobject]@{ TargetPath = $shortcut.TargetPath; Arguments = $shortcut.Arguments; WorkingDirectory = $shortcut.WorkingDirectory } | ConvertTo-Json -Compress'
    ].join('; ')
    const read = await runHiddenProcess('powershell.exe', ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-Command', script])
    if (read.exit_code !== 0 || !read.stdout.trim()) return result
    const parsed = JSON.parse(read.stdout)
    result.target_path = parsed?.TargetPath || ''
    result.arguments = parsed?.Arguments || ''
    result.working_directory = parsed?.WorkingDirectory || ''
    if (!wrapperPath) return result
    const perGamePaths = (() => {
      try {
        const candidate = getPerGameWrapperPaths(getPerGameWrappersRoot(), gameId)
        return fs.existsSync(candidate.manifestPath) ? candidate : null
      } catch {
        return null
      }
    })()
    const thin = require('./shared-runtime').thinPath(gameId)
    const thinMatch = pathEquals(result.target_path, thin) && fs.existsSync(thin)
    const targetMatches = thinMatch || (perGamePaths && pathEquals(result.target_path, perGamePaths.wrapperExePath)) ||
      (wrapperPath.toLowerCase().endsWith('.dll')
        ? path.basename(result.target_path).toLowerCase() === 'dotnet.exe' && result.arguments.toLowerCase().includes(wrapperPath.toLowerCase())
        : pathEquals(result.target_path, wrapperPath))
    if (!targetMatches) {
      result.status = 'ShortcutTargetMismatch'
      return result
    }
    const workingDirectoryMatches = !result.working_directory || (thinMatch && pathEquals(result.working_directory, path.dirname(thin))) ||
      pathEquals(result.working_directory, path.dirname(wrapperPath)) ||
      (perGamePaths && pathEquals(result.working_directory, perGamePaths.wrapperDir))
    if (!workingDirectoryMatches) {
      result.status = 'ShortcutWorkingDirectoryMismatch'
      return result
    }
    let parsedArgs
    try {
      parsedArgs = parseLaunchArguments(result.arguments)
    } catch (error) {
      result.status = error?.code === 'MissingGameIdArgument' ? 'ShortcutArgumentsMissing' : 'ShortcutArgumentsMalformed'
      return result
    }
    result.parsed_game_id = parsedArgs.game_id
    if (parsedArgs.legacy_quoted_game_id_normalized) {
      result.status = 'ShortcutArgumentsLegacyQuoted'
      return result
    }
    const sqlite = sqliteMap || await readSqliteGameIdentityMap()
    const resolved = resolveShortcutGameRecord(parsedArgs.game_id, sqlite)
    if (!resolved) {
      result.status = 'ShortcutGameIdUnresolved'
      return result
    }
    result.resolved_game_id = resolved.game_id || ''
    if (!pathEquals(result.resolved_game_id, gameId) && !pathEquals(resolved.vnite_game_id, gameId)) {
      result.status = 'ShortcutGameIdInvalid'
      return result
    }
    result.valid = true
    result.status = 'HealthyTakeover'
    return result
  } catch {
    result.status = 'LaunchResolutionFailed'
    return result
  }
}

module.exports = { inspectVgcShortcut, resolveShortcutGameRecord }
