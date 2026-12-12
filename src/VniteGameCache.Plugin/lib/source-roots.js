const path = require('path')
const pluginState = require('./state')

const { normalizePath } = require('./paths')
const { runHiddenProcess } = require('./shortcuts')
const { log } = require('./logs')

let mappedDriveRootsCache = { expiresAt: 0, roots: [] }

async function getExistingAdoptRoots(payload) {
  const configured = payload.roots || payload.root || (await pluginState.apiRef.PluginDB.getValue('existingVniteAdoptRoots', ''))
  const libraryRoot = await pluginState.apiRef.PluginDB.getValue('libraryRoot', '')
  const values = Array.isArray(configured) ? configured : splitPathList(configured)
  if (libraryRoot) values.push(libraryRoot)
  const expanded = await expandAdoptRootAliases(values)
  return [...new Set(expanded.map((value) => normalizePath(value)).filter(Boolean))]
}

function splitPathList(value) {
  return String(value || '')
    .split(/[;\r\n]+/)
    .map((item) => item.trim())
    .filter(Boolean)
}

async function expandAdoptRootAliases(values) {
  const rawRoots = values.map((value) => String(value || '').trim()).filter(Boolean)
  const driveQualifiedRoots = rawRoots.filter((value) => /^[a-zA-Z]:[\\/]/.test(value))
  const mappedRoots = await getMappedDriveRoots()
  const drivePrefixes = [...new Set([
    ...driveQualifiedRoots.map((value) => value.slice(0, 2).toUpperCase()),
    ...mappedRoots.map((mapping) => mapping.root.slice(0, 2).toUpperCase())
  ].filter(Boolean))]
  const expanded = []

  for (const root of rawRoots) {
    expanded.push(root)

    if (/^[\\/](?![\\/])/.test(root)) {
      for (const drivePrefix of drivePrefixes) {
        expanded.push(`${drivePrefix}${root}`)
      }
    }

    for (const mapping of mappedRoots) {
      if (isSameOrChildTextPath(root, mapping.displayRoot)) {
        expanded.push(replacePathPrefix(root, mapping.displayRoot, mapping.root))
      }
      if (isSameOrChildTextPath(root, mapping.root)) {
        expanded.push(replacePathPrefix(root, mapping.root, mapping.displayRoot))
      }
    }
  }

  return expanded
}

async function getMappedDriveRoots() {
  const now = Date.now()
  if (mappedDriveRootsCache.expiresAt > now) return mappedDriveRootsCache.roots

  const script = [
    '$ErrorActionPreference = "SilentlyContinue"',
    '$items = Get-PSDrive -PSProvider FileSystem | Where-Object { $_.DisplayRoot } | ForEach-Object { [pscustomobject]@{ Root = $_.Root; DisplayRoot = $_.DisplayRoot } }',
    '$items | ConvertTo-Json -Compress'
  ].join('; ')
  try {
    const result = await runHiddenProcess('powershell.exe', ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-Command', script])
    if (result.exit_code !== 0 || !result.stdout.trim()) {
      mappedDriveRootsCache = { expiresAt: now + 60_000, roots: [] }
      return []
    }
    const parsed = JSON.parse(result.stdout)
    const items = Array.isArray(parsed) ? parsed : [parsed]
    const roots = items
      .map((item) => ({
        root: normalizeDriveRoot(item?.Root || ''),
        displayRoot: normalizeDisplayRoot(item?.DisplayRoot || '')
      }))
      .filter((item) => item.root && item.displayRoot)
    mappedDriveRootsCache = { expiresAt: now + 60_000, roots }
    return roots
  } catch (error) {
    await log('mapped_drive_alias_probe_failed', { error: error.message })
    mappedDriveRootsCache = { expiresAt: now + 60_000, roots: [] }
    return []
  }
}

function normalizeDriveRoot(value) {
  const text = String(value || '').trim()
  if (!/^[a-zA-Z]:[\\/]?$/.test(text)) return ''
  return `${text.slice(0, 2)}\\`
}

function normalizeDisplayRoot(value) {
  return String(value || '').trim().replace(/[\\/]+$/, '')
}

function isSameOrChildTextPath(value, root) {
  const normalizedValue = normalizeTextPath(value)
  const normalizedRoot = normalizeTextPath(root)
  return normalizedValue === normalizedRoot || normalizedValue.startsWith(`${normalizedRoot}\\`)
}

function replacePathPrefix(value, fromRoot, toRoot) {
  const normalizedValue = normalizeTextPath(value)
  const normalizedFromRoot = normalizeTextPath(fromRoot)
  const suffix = normalizedValue === normalizedFromRoot ? '' : normalizedValue.slice(normalizedFromRoot.length).replace(/^\\+/, '')
  return suffix ? path.join(toRoot, suffix) : toRoot
}

function normalizeTextPath(value) {
  return String(value || '').replace(/\//g, '\\').replace(/\\+$/, '').toLowerCase()
}

module.exports = { getExistingAdoptRoots }
