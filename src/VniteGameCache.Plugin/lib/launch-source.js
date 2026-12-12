const fs = require('fs')
const path = require('path')

const { detectExecutableInDirectory } = require('./executables')
const { normalizePath } = require('./paths')
const { getWrapperProcessName, isWrapperShortcutPathForGame, pathEquals } = require('./routes')
const { isPerGameWrapperManagedLocalDoc, getPerGameWrappersRoot } = require('./wrapper-identity')

function resolveManualAdoptLaunchSource(manualRecord, roots) {
  const sourceRoot = manualRecord?.source_root || ''
  const executablePath = manualRecord?.executable_path || ''
  if (!sourceRoot || !executablePath) return null
  try {
    if (!fs.existsSync(sourceRoot) || !fs.statSync(sourceRoot).isDirectory()) return null
    if (!fs.existsSync(executablePath) || !fs.statSync(executablePath).isFile()) return null
  } catch {
    return null
  }
  if (!isPathUnderAnyRoot(sourceRoot, roots) && !isPathUnderAnyRoot(executablePath, roots)) return null
  if (!isPathUnderRoot(executablePath, sourceRoot)) return null
  return {
    source_root: sourceRoot,
    executable_path: executablePath,
    resolution: 'ManualSqliteExecutableSelection'
  }
}

function getLocalExecutablePath(local) {
  if (!local?.launcher) return ''
  if (local.launcher.mode === 'file') {
    return local.launcher.fileConfig?.path || local.path?.gamePath || ''
  }
  if (local.launcher.mode === 'script') {
    return local.path?.gamePath || findExistingExecutableInCommands(local.launcher.scriptConfig?.command || [])
  }
  return local.path?.gamePath || ''
}

function getLocalSourceRoot(local, executablePath) {
  return local?.utils?.rootPath || local?.utils?.markPath || path.dirname(executablePath)
}

function resolveAdoptLaunchSource(local, roots, gameName = '', manualRecord = null) {
  const manual = resolveManualAdoptLaunchSource(manualRecord, roots)
  if (manual) return manual

  const sourceRoot = getLocalDirectoryRoot(local)
  const executablePath = getLocalExecutablePath(local)

  if (sourceRoot && isPathUnderAnyRoot(sourceRoot, roots)) {
    if (executablePath && !executablePath.toLowerCase().endsWith('.lnk') && isPathUnderRoot(executablePath, sourceRoot)) {
      return {
        source_root: sourceRoot,
        executable_path: executablePath,
        resolution: 'StableRootExistingExecutablePath'
      }
    }

    const detected = detectExecutableInDirectory(sourceRoot, gameName)
    if (!detected.executable_path) {
      return {
        source_root: sourceRoot,
        reason: detected.reason,
        candidates: detected.candidates
      }
    }

    return {
      source_root: sourceRoot,
      executable_path: detected.executable_path,
      resolution: 'StableRootDirectoryExecutableDetected',
      candidates: detected.candidates
    }
  }

  if (!sourceRoot) {
    if (executablePath && !executablePath.toLowerCase().endsWith('.lnk')) {
      const executableSourceRoot = getLocalSourceRoot(local, executablePath)
      if (isPathUnderAnyRoot(executableSourceRoot, roots) || isPathUnderAnyRoot(executablePath, roots)) {
        return {
          source_root: executableSourceRoot,
          executable_path: executablePath,
          resolution: 'ExecutablePathFallback'
        }
      }
    }
    return { reason: 'missing_source_root' }
  }

  return { source_root: sourceRoot, reason: 'outside_adopt_roots' }
}

function isPathUnderRoot(value, root) {
  const normalizedValue = normalizePath(value)
  const normalizedRoot = normalizePath(root)
  return normalizedValue === normalizedRoot || normalizedValue.startsWith(`${normalizedRoot}${path.sep}`)
}

function isWrapperManagedLocalDocComplete(local, wrapperPath, gameId, game) {
  if (!local?.launcher) return false
  const monitorProcessName = getWrapperProcessName(wrapperPath)
  const gamePath = local.path?.gamePath || ''
  const launcherPath = local.launcher.fileConfig?.path || ''
  const perGameMonitorValid = isPerGameWrapperManagedLocalDoc(local, gameId, getPerGameWrappersRoot())
  return local.launcher.mode === 'file' &&
    isWrapperShortcutPathForGame(gamePath, gameId) &&
    isWrapperShortcutPathForGame(launcherPath, gameId) &&
    pathEquals(gamePath, launcherPath) &&
    (perGameMonitorValid || pathEquals(local.launcher.fileConfig?.monitorPath, monitorProcessName)) &&
    pathEquals(local.utils?.rootPath, game.source_root) &&
    pathEquals(local.utils?.markPath, game.source_root)
}

function isInternalGameSnapshotCurrent(internal, game) {
  if (!internal) return false
  return pathEquals(internal.source_root, game.source_root) &&
    pathEquals(internal.executable_path, game.executable_path) &&
    Boolean(internal.cache_root)
}

function getLocalDirectoryRoot(local) {
  for (const value of [local?.utils?.rootPath, local?.utils?.markPath, local?.path?.gamePath]) {
    if (!value) continue
    try {
      if (fs.existsSync(value) && fs.statSync(value).isDirectory()) {
        return value
      }
    } catch {
      continue
    }
  }
  return ''
}

function findExistingExecutableInCommands(commands) {
  if (!Array.isArray(commands)) return ''
  for (const command of commands) {
    const matches = String(command).match(/"([^"]+\.exe)"|([^\s"]+\.exe)/gi) || []
    for (const match of matches) {
      const executable = match.replace(/^"|"$/g, '')
      if (fs.existsSync(executable)) {
        return executable
      }
    }
  }
  return ''
}

function getOriginalScriptJson(local) {
  if (local?.launcher?.mode !== 'script') return ''
  const command = local.launcher.scriptConfig?.command || []
  if (!Array.isArray(command) || command.length === 0) return ''
  return JSON.stringify(command)
}

function isPathUnderAnyRoot(value, roots) {
  const normalized = normalizePath(value)
  return roots.some((root) => normalized === root || normalized.startsWith(`${root}${path.sep}`))
}

function validateAdoptRoot(sourceRoot, roots) {
  if (!sourceRoot) {
    return { allowed: false, reason: 'missing_source_root' }
  }
  if (!Array.isArray(roots) || roots.length === 0) {
    return { allowed: false, reason: 'no_configured_adopt_roots' }
  }
  if (!isPathUnderAnyRoot(sourceRoot, roots)) {
    return { allowed: false, reason: 'outside_configured_adopt_roots' }
  }
  return { allowed: true, reason: '' }
}

module.exports = {
  validateAdoptRoot,
  getLocalExecutablePath,
  getLocalSourceRoot,
  getLocalDirectoryRoot,
  resolveAdoptLaunchSource,
  isWrapperManagedLocalDocComplete,
  isInternalGameSnapshotCurrent,
  getOriginalScriptJson,
  isPathUnderRoot
}
