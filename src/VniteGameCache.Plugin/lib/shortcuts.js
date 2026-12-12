const path = require('path')
const fs = require('fs')
const { spawn } = require('child_process')
const pluginState = require('./state')

const { buildLaunchArguments } = require('./arguments')
const { getLocalAppDataRoot } = require('./paths')

function buildWrapperCommand(wrapperPath, gameId) {
  const launchArguments = buildLaunchArguments(gameId)
  if (wrapperPath.toLowerCase().endsWith('.dll')) {
    return `dotnet ${quoteCmdArg(wrapperPath)} ${launchArguments}`
  }
  return `${quoteCmdArg(wrapperPath)} ${launchArguments}`
}

async function ensureWrapperShortcut(gameOrId, wrapperPath) {
  const gameId = typeof gameOrId === 'string' ? gameOrId : gameOrId.game_id
  const displayName = typeof gameOrId === 'string' ? '' : (gameOrId.display_name || gameOrId.name || '')
  const sourceRoot = typeof gameOrId === 'string' ? '' : (gameOrId.source_root || '')
  const shortcutRoot =
    (await pluginState.apiRef.PluginDB.getValue('launcherShortcutRoot', '')) ||
    path.join(getLocalAppDataRoot(), 'launchers')
  fs.mkdirSync(shortcutRoot, { recursive: true })
  const candidatePaths = [
    path.join(shortcutRoot, buildShortcutFileName(displayName, gameId)),
    path.join(shortcutRoot, `${sanitizeShortcutFileName(gameId, gameId, 110)}.lnk`)
  ]
  const wrapperDirectory = path.dirname(wrapperPath)
  const targetPath = wrapperPath.toLowerCase().endsWith('.dll')
    ? ((await pluginState.apiRef.PluginDB.getValue('dotnetHostPath', '')) || 'dotnet.exe')
    : wrapperPath
  const launchArguments = buildLaunchArguments(gameId)
  const argumentsText = wrapperPath.toLowerCase().endsWith('.dll')
    ? `${quoteShortcutArg(wrapperPath)} ${launchArguments}`
    : launchArguments
  const errors = []
  for (const shortcutPath of candidatePaths) {
    const script = [
      '$shell = New-Object -ComObject WScript.Shell',
      `$shortcut = $shell.CreateShortcut(${quotePowerShellArg(shortcutPath)})`,
      `$shortcut.TargetPath = ${quotePowerShellArg(targetPath)}`,
      `$shortcut.Arguments = ${quotePowerShellArg(argumentsText)}`,
      `$shortcut.WorkingDirectory = ${quotePowerShellArg(wrapperDirectory)}`,
      '$shortcut.WindowStyle = 7',
      `$shortcut.Description = ${quotePowerShellArg(`Vnite Game Cache launcher; game_id=${gameId}; source_root=${sourceRoot}`)}`,
      '$shortcut.Save()'
    ].join('; ')
    const result = await runHiddenProcess('powershell.exe', ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-Command', script])
    if (result.exit_code === 0) {
      return shortcutPath
    }
    errors.push(result.stderr || String(result.exit_code))
  }
  throw new Error(`Failed to create wrapper shortcut: ${errors.join(' | ')}`)
}

function buildShortcutFileName(displayName, gameId) {
  const shortId = String(gameId).replace(/[^a-zA-Z0-9]/g, '').slice(0, 8) || 'unknown'
  const name = sanitizeShortcutFileName(displayName || gameId, gameId, 70)
  return `${name} [GameId-${shortId}] ${gameId} - Vnite缓存启动.lnk`
}

function sanitizeFileName(value) {
  return sanitizeShortcutFileName(value, '', 120)
}

function sanitizeShortcutFileName(value, gameId = '', maxLength = 120) {
  const reserved = new Set(['CON', 'PRN', 'AUX', 'NUL', 'COM1', 'COM2', 'COM3', 'COM4', 'COM5', 'COM6', 'COM7', 'COM8', 'COM9', 'LPT1', 'LPT2', 'LPT3', 'LPT4', 'LPT5', 'LPT6', 'LPT7', 'LPT8', 'LPT9'])
  let sanitized = String(value || gameId || 'Vnite 游戏')
    .replace(/[<>:"/\\|?*\x00-\x1f]/g, '_')
    .replace(/\s+/g, ' ')
    .trim()
    .replace(/[ .]+$/g, '')
  if (!sanitized || reserved.has(sanitized.toUpperCase())) {
    sanitized = `VGC-${String(gameId || 'game').replace(/[^a-zA-Z0-9-]/g, '').slice(0, 36) || 'game'}`
  }
  if (sanitized.length > maxLength) {
    sanitized = sanitized.slice(0, maxLength).replace(/[ .]+$/g, '')
  }
  return sanitized || 'Vnite 游戏'
}

function quotePowerShellArg(value) {
  return `'${String(value).replace(/'/g, "''")}'`
}

function quoteShortcutArg(value) {
  return `"${String(value).replace(/"/g, '\\"')}"`
}

function runHiddenProcess(fileName, args) {
  const child = spawn(fileName, args, {
    windowsHide: true,
    stdio: ['ignore', 'pipe', 'pipe']
  })
  const stdout = []
  const stderr = []
  child.stdout.on('data', (data) => stdout.push(data.toString('utf8')))
  child.stderr.on('data', (data) => stderr.push(data.toString('utf8')))
  return new Promise((resolve, reject) => {
    child.on('error', reject)
    child.on('exit', (code) => resolve({ exit_code: code, stdout: stdout.join(''), stderr: stderr.join('') }))
  })
}

function quoteCmdArg(value) {
  return `"${String(value).replace(/"/g, '\\"')}"`
}

module.exports = {
  ensureWrapperShortcut,
  quotePowerShellArg,
  runHiddenProcess,
  buildWrapperCommand,
  sanitizeShortcutFileName
}
