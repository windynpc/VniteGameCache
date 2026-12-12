const path = require('path')
const os = require('os')
const fs = require('fs')
const crypto = require('crypto')

function getLocalAppDataRoot() {
  const envRoot = String(process.env.VGC_DATA_ROOT || '').trim()
  if (envRoot) {
    return path.resolve(envRoot)
  }
  const argPrefix = '--vgc-data-root='
  const cliArg = Array.isArray(process.argv)
    ? process.argv.find((arg) => typeof arg === 'string' && arg.toLowerCase().startsWith(argPrefix))
    : ''
  if (cliArg) {
    const cliRoot = cliArg.slice(argPrefix.length).trim().replace(/^"|"$/g, '')
    if (cliRoot) {
      return path.resolve(cliRoot)
    }
  }
  return path.join(process.env.LOCALAPPDATA || os.tmpdir(), 'VniteGameCache')
}

function getCommandsRoot() {
  try {
    const settingsPath = path.join(getLocalAppDataRoot(), 'config', 'settings.json')
    if (fs.existsSync(settingsPath)) {
      const settings = JSON.parse(fs.readFileSync(settingsPath, 'utf8'))
      if (typeof settings.commands_root === 'string' && settings.commands_root.trim()) {
        return settings.commands_root
      }
    }
  } catch {
  }

  return path.join(getLocalAppDataRoot(), 'commands')
}

function writeCommandResult(resultPath, result) {
  const tempPath = `${resultPath}.${process.pid}.${crypto.randomUUID()}.tmp`
  try {
    fs.writeFileSync(tempPath, JSON.stringify(result, null, 2), 'utf8')
    fs.renameSync(tempPath, resultPath)
  } finally {
    fs.rmSync(tempPath, { force: true })
  }
}

function mbToBytes(value) {
  const number = Number(value)
  if (!Number.isFinite(number) || number <= 0) return 0
  return Math.floor(number * 1024 * 1024)
}

function normalizePath(value) {
  if (!value) return ''
  try {
    return path.resolve(String(value)).replace(/[\\/]+$/, '').toLowerCase()
  } catch {
    return String(value).replace(/[\\/]+$/, '').toLowerCase()
  }
}

function buildCacheRoot(defaultCacheRoot, folderName, gameId) {
  const suffix = gameId.length > 8 ? gameId.slice(-8) : gameId
  return path.join(defaultCacheRoot, `${sanitizePathSegment(folderName || 'game')}-${suffix}`)
}

function sanitizePathSegment(value) {
  let sanitized = String(value).replace(/[<>:"/\\|?*\x00-\x1F]/g, '_').trim().replace(/\.+$/g, '')
  sanitized = sanitized.replace(/\s+/g, ' ')
  if (!sanitized) sanitized = 'game'
  const reserved = new Set(['con', 'prn', 'aux', 'nul', 'com1', 'com2', 'com3', 'com4', 'com5', 'com6', 'com7', 'com8', 'com9', 'lpt1', 'lpt2', 'lpt3', 'lpt4', 'lpt5', 'lpt6', 'lpt7', 'lpt8', 'lpt9'])
  if (reserved.has(sanitized.toLowerCase())) sanitized = 'game'
  return sanitized.length > 48 ? sanitized.slice(0, 48).trim() : sanitized
}

module.exports = {
  getLocalAppDataRoot,
  mbToBytes,
  getCommandsRoot,
  writeCommandResult,
  buildCacheRoot,
  normalizePath
}
