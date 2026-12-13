const { thinPath, deployThin, removeThin } = require('./lib/shared-runtime')
const crypto = require('crypto')
const fs = require('fs')
const path = require('path')
const { spawnSync } = require('child_process')

const GUID_REGEX = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i
const MANIFEST_FILE_NAME = '.vgc-wrapper-manifest.json'

const REQUIRED_RUNTIME_FILES = [
  'VniteGameCache.Wrapper.exe',
  'VniteGameCache.Wrapper.dll',
  'VniteGameCache.Wrapper.deps.json',
  'VniteGameCache.Wrapper.runtimeconfig.json',
  'VniteGameCache.Agent.exe',
  'VniteGameCache.Agent.dll',
  'VniteGameCache.Agent.deps.json',
  'VniteGameCache.Agent.runtimeconfig.json',
  'e_sqlite3.dll',
  'VniteGameCache.Contracts.dll',
  'VniteGameCache.Persistence.dll',
  'VniteGameCache.Caching.dll',
  'VniteGameCache.Indexing.dll',
  'VniteGameCache.LibraryImport.dll',
  'VniteGameCache.Launching.dll'
]

function normalizeGuid(gameId) {
  const value = String(gameId || '').trim().toLowerCase()
  if (!GUID_REGEX.test(value)) {
    throw new Error(`Invalid canonical GUID gameId: ${gameId}`)
  }
  return value
}

function assertSafeNonRootPath(targetPath, label) {
  if (!targetPath || !String(targetPath).trim()) {
    throw new Error(`${label} cannot be empty`)
  }
  const resolved = path.resolve(String(targetPath))
  const parsed = path.parse(resolved)
  if (resolved === parsed.root || resolved.replace(/[\\/]+$/, '') === parsed.root.replace(/[\\/]+$/, '')) {
    throw new Error(`${label} cannot be a filesystem root: ${resolved}`)
  }
  return resolved
}

function assertNotReparsePoint(targetPath, label) {
  if (!fs.existsSync(targetPath)) return
  const stat = fs.lstatSync(targetPath)
  if (stat.isSymbolicLink()) {
    throw new Error(`${label} cannot be a reparse point / symlink: ${targetPath}`)
  }
}

function sha256File(filePath) {
  const hash = crypto.createHash('sha256')
  hash.update(fs.readFileSync(filePath))
  return hash.digest('hex')
}

function shouldIncludeRelativeFile(relPosix) {
  const lower = relPosix.toLowerCase()
  const base = path.posix.basename(lower)
  if (base.includes('.bak-') || base.endsWith('.bak') || base.endsWith('.pdb')) return false
  if (base === 'vgc.launcher.exe') return false
  if (base.startsWith('vnitegamecache.controlpanel')) return false
  if (base.startsWith('vnitegamecache.testgame')) return false
  if (lower.startsWith('integrations/')) return false
  if (lower.startsWith('runtimes/') && !lower.startsWith('runtimes/win-x64/')) return false
  return true
}

/**
 * Collects all same-build Wrapper + Agent runtime files from a shared bin directory.
 * @param {string} sourceBinDir
 */
function collectSameBuildRuntimeFiles(sourceBinDir) {
  const root = assertSafeNonRootPath(sourceBinDir, 'sourceBinDir')
  if (!fs.existsSync(root) || !fs.statSync(root).isDirectory()) {
    throw new Error(`sourceBinDir does not exist: ${root}`)
  }

  const collected = []
  const stack = [root]
  while (stack.length > 0) {
    const current = stack.pop()
    for (const entry of fs.readdirSync(current, { withFileTypes: true })) {
      const full = path.join(current, entry.name)
      if (entry.isSymbolicLink()) continue
      if (entry.isDirectory()) {
        stack.push(full)
        continue
      }
      if (!entry.isFile()) continue
      const relPosix = path.relative(root, full).split(path.sep).join('/')
      if (!shouldIncludeRelativeFile(relPosix)) continue
      collected.push({
        relative_path: relPosix,
        source_path: full,
        size_bytes: fs.statSync(full).size
      })
    }
  }

  const relSet = new Set(collected.map((item) => item.relative_path.toLowerCase()))
  for (const required of REQUIRED_RUNTIME_FILES) {
    if (!relSet.has(required.toLowerCase())) {
      throw new Error(`Missing required runtime file in ${root}: ${required}`)
    }
  }

  collected.sort((a, b) => a.relative_path.localeCompare(b.relative_path, 'en'))
  return collected
}

/**
 * Deploys or upgrades a complete same-build Wrapper + Agent copy into `<wrappersRoot>/<gameId>/`.
 */
function deployPerGameWrapper({ gameId, sourceBinDir, wrappersRoot }) {
  const canonicalId = normalizeGuid(gameId)
  const resolvedRoot = assertSafeNonRootPath(wrappersRoot, 'wrappersRoot')
  assertNotReparsePoint(resolvedRoot, 'wrappersRoot')
  fs.mkdirSync(resolvedRoot, { recursive: true })

  const targetDir = path.join(resolvedRoot, canonicalId)
  assertNotReparsePoint(targetDir, 'targetDir')

  const files = collectSameBuildRuntimeFiles(sourceBinDir)
  const stageDir = path.join(resolvedRoot, `.stage-${canonicalId}-${crypto.randomUUID().slice(0, 8)}`)
  const prevDir = path.join(resolvedRoot, `.prev-${canonicalId}-${Date.now()}`)

  fs.mkdirSync(stageDir, { recursive: true })
  try {
    const manifestFiles = []
    let totalBytes = 0
    for (const file of files) {
      const destPath = path.join(stageDir, file.relative_path.split('/').join(path.sep))
      fs.mkdirSync(path.dirname(destPath), { recursive: true })
      fs.copyFileSync(file.source_path, destPath)
      const sourceHash = sha256File(file.source_path)
      const destHash = sha256File(destPath)
      if (sourceHash !== destHash) {
        throw new Error(`SHA-256 verification failed after copy: ${file.relative_path}`)
      }
      totalBytes += file.size_bytes
      manifestFiles.push({
        relative_path: file.relative_path,
        size_bytes: file.size_bytes,
        sha256: destHash
      })
    }

    const fingerprintInput = manifestFiles.map((f) => `${f.relative_path}:${f.sha256}`).join('\n')
    const buildFingerprint = crypto.createHash('sha256').update(fingerprintInput, 'utf8').digest('hex')
    const wrapperExeEntry = manifestFiles.find((f) => f.relative_path.toLowerCase() === 'vnitegamecache.wrapper.exe')
    const wrapperDllEntry = manifestFiles.find((f) => f.relative_path.toLowerCase() === 'vnitegamecache.wrapper.dll')

    const manifest = {
      schema_version: 1,
      game_id: canonicalId,
      source_bin_dir: path.resolve(sourceBinDir),
      deployed_utc: new Date().toISOString(),
      build_fingerprint: buildFingerprint,
      wrapper_exe_sha256: wrapperExeEntry.sha256,
      wrapper_dll_sha256: wrapperDllEntry.sha256,
      file_count: manifestFiles.length,
      total_bytes: totalBytes,
      files: manifestFiles
    }
    fs.writeFileSync(path.join(stageDir, MANIFEST_FILE_NAME), JSON.stringify(manifest, null, 2), 'utf8')

    let hadExisting = false
    if (fs.existsSync(targetDir)) {
      fs.renameSync(targetDir, prevDir)
      hadExisting = true
    }

    try {
      fs.renameSync(stageDir, targetDir)
    } catch (swapError) {
      if (hadExisting && fs.existsSync(prevDir) && !fs.existsSync(targetDir)) {
        fs.renameSync(prevDir, targetDir)
      }
      throw swapError
    }

    if (hadExisting && fs.existsSync(prevDir)) {
      fs.rmSync(prevDir, { recursive: true, force: true })
    }

    return {
      game_id: canonicalId,
      wrapper_dir: targetDir,
      wrapper_exe_path: path.join(targetDir, 'VniteGameCache.Wrapper.exe'),
      wrapper_exe_sha256: wrapperExeEntry.sha256,
      wrapper_dll_sha256: wrapperDllEntry.sha256,
      build_fingerprint: buildFingerprint,
      file_count: manifestFiles.length,
      total_bytes: totalBytes
    }
  } finally {
    if (fs.existsSync(stageDir)) {
      fs.rmSync(stageDir, { recursive: true, force: true })
    }
  }
}

function quotePs(value) {
  return `'${String(value || '').replace(/'/g, "''")}'`
}

function runPowerShell(script) {
  const res = spawnSync('powershell.exe', ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-Command', script], {
    windowsHide: true,
    encoding: 'utf8'
  })
  if (res.error) throw res.error
  if (res.status !== 0) {
    throw new Error(`PowerShell exited with ${res.status}: ${(res.stderr || res.stdout || '').trim()}`)
  }
  return (res.stdout || '').trim()
}

function readShortcutInfo(shortcutPath) {
  const resolved = path.resolve(String(shortcutPath))
  if (!fs.existsSync(resolved)) {
    throw new Error(`Shortcut does not exist: ${resolved}`)
  }
  const script = [
    '$sh = New-Object -ComObject WScript.Shell',
    `$sc = $sh.CreateShortcut(${quotePs(resolved)})`,
    '[PSCustomObject]@{ TargetPath = $sc.TargetPath; Arguments = $sc.Arguments; WorkingDirectory = $sc.WorkingDirectory; Description = $sc.Description; WindowStyle = $sc.WindowStyle } | ConvertTo-Json -Compress'
  ].join('; ')
  return JSON.parse(runPowerShell(script))
}

function writeShortcut({ shortcutPath, targetPath, argumentsText, workingDirectory, description = '', windowStyle = 7 }) {
  const resolved = assertSafeNonRootPath(shortcutPath, 'shortcutPath')
  fs.mkdirSync(path.dirname(resolved), { recursive: true })
  const lines = [
    '$sh = New-Object -ComObject WScript.Shell',
    `$sc = $sh.CreateShortcut(${quotePs(resolved)})`,
    `$sc.TargetPath = ${quotePs(targetPath)}`,
    `$sc.Arguments = ${quotePs(argumentsText || '')}`,
    `$sc.WorkingDirectory = ${quotePs(workingDirectory || path.dirname(targetPath))}`,
    `$sc.WindowStyle = ${Number.isFinite(windowStyle) ? windowStyle : 7}`
  ]
  if (description && String(description).trim()) {
    lines.push(`$sc.Description = ${quotePs(description)}`)
  }
  lines.push('$sc.Save()')
  runPowerShell(lines.join('; '))

  const readBack = readShortcutInfo(resolved)
  if (String(readBack.TargetPath || '').toLowerCase() !== String(targetPath).toLowerCase() ||
      String(readBack.Arguments || '').trim() !== String(argumentsText || '').trim() ||
      String(readBack.WorkingDirectory || '').toLowerCase() !== String(workingDirectory || path.dirname(targetPath)).toLowerCase()) {
    throw new Error(`Shortcut read-back mismatch for ${resolved}: ${JSON.stringify(readBack)}`)
  }
  return readBack
}

function cloneJson(value) {
  return value == null ? value : JSON.parse(JSON.stringify(value))
}

function getPerGameWrapperPaths(wrappersRoot, gameId) {
  const canonicalId = normalizeGuid(gameId)
  const resolvedRoot = assertSafeNonRootPath(wrappersRoot, 'wrappersRoot')
  const wrapperDir = path.join(resolvedRoot, canonicalId)
  return {
    canonicalId,
    wrappersRoot: resolvedRoot,
    wrapperDir,
    wrapperExePath: path.join(wrapperDir, 'VniteGameCache.Wrapper.exe'),
    manifestPath: path.join(wrapperDir, MANIFEST_FILE_NAME)
  }
}

function commandLineMatchesGameId(commandLine, canonicalId) {
  if (!commandLine || !canonicalId) return false
  const escaped = String(canonicalId).replace(/[.*+?^${}()|[\]\\]/g, '\\$&')
  const pattern = new RegExp(`--game-id(?:=|\\s+)['"]?\\{?${escaped}\\}?['"]?(?:\\s|$)`, 'i')
  return pattern.test(String(commandLine))
}

function queryWrapperProcesses() {
  const script = [
    '$procs = Get-CimInstance Win32_Process -Filter "Name=\'VniteGameCache.Wrapper.exe\' OR Name=\'VGC.Launcher.exe\' OR Name=\'dotnet.exe\'" -ErrorAction Stop',
    'if ($null -eq $procs) { "[]" } else { @($procs | ForEach-Object { [PSCustomObject]@{ ProcessId = $_.ProcessId; Name = $_.Name; ExecutablePath = $_.ExecutablePath; CommandLine = $_.CommandLine } }) | ConvertTo-Json -Compress }'
  ].join('; ')
  const raw = runPowerShell(script)
  if (!raw) throw new Error("Missing wrapper process query result")
  const parsed = JSON.parse(raw)
  return Array.isArray(parsed) ? parsed : [parsed]
}

function probeWrapperProcessState({ gameId = '', wrapperExePath = '', queryProcesses = queryWrapperProcesses } = {}) {
  const canonicalId = gameId ? normalizeGuid(gameId) : ''
  const targetExe = wrapperExePath && String(wrapperExePath).trim()
    ? path.resolve(String(wrapperExePath)).toLowerCase()
    : ''
  let list
  try {
    list = queryProcesses()
    if (!Array.isArray(list)) {
      return { state: 'unknown', running: false, unknown: true, reason: 'process_probe_invalid', error: 'Expected array from process query' }
    }
  } catch (error) {
    return { state: 'unknown', running: false, unknown: true, reason: 'process_probe_failed', error: error.message }
  }

  const matchedPids = []
  let incompleteProcessDetails = false
  for (const item of list) {
    if (!item || typeof item !== 'object' || !item.Name || !Number.isInteger(item.ProcessId)) {
      incompleteProcessDetails = true
      continue
    }
    const exePath = item.ExecutablePath ? path.resolve(String(item.ExecutablePath)).toLowerCase() : ''
    const cmdLine = String(item.CommandLine || '')
    const nameLower = String(item.Name || '').toLowerCase()
    if (nameLower === 'vgc.launcher.exe') {
      if (!exePath) incompleteProcessDetails = true
      else if (canonicalId && path.basename(path.dirname(exePath)) === canonicalId) matchedPids.push(item.ProcessId)
      continue
    }
    const matchesPerGameExe = Boolean(targetExe && exePath && exePath === targetExe)
    const isWrapperProc = nameLower === 'vnitegamecache.wrapper.exe' || cmdLine.toLowerCase().includes('vnitegamecache.wrapper')
    const matchesLegacyShared = Boolean(canonicalId && isWrapperProc && commandLineMatchesGameId(cmdLine, canonicalId))
    if (!matchesPerGameExe && !cmdLine.trim() && (nameLower === 'vnitegamecache.wrapper.exe' || nameLower === 'dotnet.exe')) {
      incompleteProcessDetails = true
    }
    if (matchesPerGameExe || matchesLegacyShared) {
      if (item.ProcessId != null) matchedPids.push(item.ProcessId)
    }
  }

  if (matchedPids.length > 0) {
    return { state: 'running', running: true, unknown: false, reason: 'wrapper_process_active', matched_pids: matchedPids }
  }
  if (incompleteProcessDetails) {
    return { state: 'unknown', running: false, unknown: true, reason: 'process_details_unavailable' }
  }
  return { state: 'stopped', running: false, unknown: false, reason: 'not_running', matched_pids: [] }
}

async function resolveRunningCheck(isGameRunning, canonicalId, wrapperExePath) {
  let raw
  try {
    raw = isGameRunning
      ? await isGameRunning(canonicalId, wrapperExePath)
      : probeWrapperProcessState({ gameId: canonicalId, wrapperExePath })
  } catch (error) {
    return { state: 'unknown', running: false, unknown: true, reason: 'process_probe_failed', error: error.message }
  }
  if (raw === true) return { state: 'running', running: true, unknown: false, reason: 'game_running' }
  if (raw === false) return { state: 'stopped', running: false, unknown: false, reason: 'not_running' }
  if (raw && typeof raw === 'object') {
    if (raw.state === 'unknown' || raw.unknown === true) {
      return { state: 'unknown', running: false, unknown: true, reason: raw.reason || 'process_state_unknown', error: raw.error || null }
    }
    if (raw.state === 'running' || raw.running === true) {
      return { state: 'running', running: true, unknown: false, reason: raw.reason || 'game_running' }
    }
    if (raw.state === 'stopped' || raw.running === false) {
      return { state: 'stopped', running: false, unknown: false, reason: raw.reason || 'not_running' }
    }
  }
  return { state: 'unknown', running: false, unknown: true, reason: 'process_probe_unrecognized' }
}

function isPerGameWrapperProcessRunning(wrapperExePath, gameId = '') {
  if (!wrapperExePath && !gameId) return false
  return probeWrapperProcessState({ gameId, wrapperExePath }).state === 'running'
}

function tokenizeArgsText(argumentsText) {
  const tokens = []
  let current = ''
  let inQuotes = false
  for (const ch of String(argumentsText || '')) {
    if (ch === '"') {
      current += ch
      inQuotes = !inQuotes
      continue
    }
    if (/\s/.test(ch) && !inQuotes) {
      if (current) {
        tokens.push(current)
        current = ''
      }
      continue
    }
    current += ch
  }
  if (current) tokens.push(current)
  return tokens
}

function buildCanonicalShortcutArgs(canonicalId, existingArguments = '', extraWrapperArgs = '') {
  const baseArgs = `--game-id=${canonicalId}`
  if (extraWrapperArgs && String(extraWrapperArgs).trim()) {
    return `${baseArgs} ${String(extraWrapperArgs).trim()}`
  }
  const tokens = tokenizeArgsText(existingArguments)
  const remaining = []
  for (let i = 0; i < tokens.length; i++) {
    const token = tokens[i]
    const unquoted = token.replace(/^['"]|['"]$/g, '').toLowerCase()
    if (unquoted.startsWith('--game-id=')) continue
    if (unquoted === '--game-id') {
      i++
      continue
    }
    remaining.push(token)
  }
  return remaining.length > 0 ? `${baseArgs} ${remaining.join(' ')}` : baseArgs
}

function buildPerGameShortcutName(displayName, gameId) {
  const clean = String(displayName || gameId)
    .replace(/[<>:"/\\|?*\x00-\x1f]/g, '_')
    .replace(/\s+/g, ' ')
    .trim()
    .slice(0, 60) || gameId
  return `${clean} [${gameId.slice(0, 8)}].lnk`
}

/**
 * Pure preparation helper (zero disk mutation). Preserves prior pre-migration snapshot on retry.
 */
function preparePerGameWrapperMigration({
  gameId,
  displayName = '',
  localDoc,
  wrappersRoot,
  shortcutRoot,
  extraWrapperArgs = '',
  existingBackup = null,
  route = 'v1'
}) {
  const paths = getPerGameWrapperPaths(wrappersRoot, gameId)
  if (route === 'v2') {
    paths.wrapperExePath = thinPath(paths.canonicalId)
    paths.wrapperDir = path.dirname(paths.wrapperExePath)
  }
  const canonicalId = paths.canonicalId
  if (!localDoc || typeof localDoc !== 'object') {
    throw new Error(`localDoc is required for ${canonicalId}`)
  }

  const resolvedShortcutRoot = assertSafeNonRootPath(shortcutRoot, 'shortcutRoot')
  // Always preserve the original pre-migration snapshot whenever a prior backup exists (including repair of a 'migrated' entry).
  const preservePriorSnapshot = Boolean(existingBackup && existingBackup.local_doc)

  let originalShortcut = preservePriorSnapshot ? cloneJson(existingBackup.original_shortcut || null) : null
  const existingShortcutPath = localDoc?.launcher?.fileConfig?.path || localDoc?.path?.gamePath || ''
  if (!preservePriorSnapshot && existingShortcutPath && existingShortcutPath.toLowerCase().endsWith('.lnk') && fs.existsSync(existingShortcutPath)) {
    originalShortcut = {
      shortcut_path: path.resolve(existingShortcutPath),
      ...readShortcutInfo(existingShortcutPath)
    }
  }

  const shortcutPath =
    (preservePriorSnapshot && existingBackup.migrated_shortcut_path) ||
    originalShortcut?.shortcut_path ||
    path.join(resolvedShortcutRoot, buildPerGameShortcutName(displayName, canonicalId))

  const baseLocalDoc = preservePriorSnapshot ? cloneJson(existingBackup.local_doc) : cloneJson(localDoc)
  const argsText = buildCanonicalShortcutArgs(canonicalId, originalShortcut?.Arguments || '', extraWrapperArgs)

  if (
    route === 'v1' && existingBackup?.state === 'migrated' &&
    localDoc?.launcher?.mode === 'file' &&
    localDoc?.launcher?.fileConfig?.monitorMode === 'file' &&
    String(localDoc?.launcher?.fileConfig?.monitorPath || '').toLowerCase() === paths.wrapperExePath.toLowerCase() &&
    fs.existsSync(paths.manifestPath) &&
    fs.existsSync(paths.wrapperExePath) &&
    fs.existsSync(path.join(paths.wrapperDir, 'VniteGameCache.Wrapper.dll')) &&
    fs.existsSync(shortcutPath)
  ) {
    try {
      const currentLnk = readShortcutInfo(shortcutPath)
      if (String(currentLnk.TargetPath || '').toLowerCase() === paths.wrapperExePath.toLowerCase()) {
        return {
          already_migrated: true,
          game_id: canonicalId,
          shortcut_path: shortcutPath,
          args_text: argsText,
          wrapper_dir: paths.wrapperDir,
          wrapper_exe_path: paths.wrapperExePath,
          backup: cloneJson(existingBackup),
          next_local_doc: cloneJson(localDoc)
        }
      }
    } catch {
      // Proceed with repair/migration if shortcut read-back fails.
    }
  }

  const nextLocal = cloneJson(localDoc)
  nextLocal._id = nextLocal._id || canonicalId
  nextLocal.path = {
    ...(nextLocal.path || {}),
    gamePath: shortcutPath,
    savePaths: Array.isArray(nextLocal.path?.savePaths) ? nextLocal.path.savePaths : [],
    screenshotPath: nextLocal.path?.screenshotPath || ''
  }
  nextLocal.launcher = {
    ...(nextLocal.launcher || {}),
    mode: 'file',
    fileConfig: {
      ...(nextLocal.launcher?.fileConfig || {}),
      path: shortcutPath,
      args: [],
      monitorMode: 'file',
      monitorPath: paths.wrapperExePath
    },
    urlConfig: {
      url: '',
      browserPath: '',
      monitorMode: 'process',
      monitorPath: '',
      ...(nextLocal.launcher?.urlConfig || {})
    },
    scriptConfig: {
      ...(nextLocal.launcher?.scriptConfig || {}),
      workingDirectory: paths.wrapperDir,
      command: [],
      monitorMode: 'file',
      monitorPath: paths.wrapperExePath
    },
    useMagpie: Boolean(nextLocal.launcher?.useMagpie)
  }

  const backup = {
    schema_version: 2,
    route,
    state: 'migrating',
    game_id: canonicalId,
    backed_up_utc: (preservePriorSnapshot && existingBackup.backed_up_utc) || new Date().toISOString(),
    local_doc: baseLocalDoc,
    original_shortcut: originalShortcut,
    migrated_shortcut_path: shortcutPath,
    per_game_wrapper_dir: paths.wrapperDir,
    per_game_wrapper_exe: paths.wrapperExePath
  }

  return {
    already_migrated: false,
    game_id: canonicalId,
    shortcut_path: shortcutPath,
    args_text: argsText,
    wrapper_dir: paths.wrapperDir,
    wrapper_exe_path: paths.wrapperExePath,
    backup,
    next_local_doc: nextLocal
  }
}

/**
 * Failure-safe single-entry migration: persists rollback snapshot BEFORE deploying Wrapper or rewriting .lnk/GameDB.
 */
async function migrateEntryTransaction({
  gameId,
  displayName = '',
  localDoc,
  sourceBinDir,
  wrappersRoot,
  shortcutRoot,
  extraWrapperArgs = '',
  existingBackup = null,
  persistBackup,
  writeGameLocal,
  verifyGameLocal = null,
  isGameRunning = null,
  beforeWriteGameLocal = null,
  route = 'v1'
}) {
  if (!['v1', 'v2'].includes(route)) throw Error('Unknown launcher route')
  if (typeof persistBackup !== 'function') throw new Error('persistBackup callback is required')
  if (typeof writeGameLocal !== 'function') throw new Error('writeGameLocal callback is required')

  const paths = getPerGameWrapperPaths(wrappersRoot, gameId)
  const canonicalId = paths.canonicalId
  const processCheck = await resolveRunningCheck(isGameRunning, canonicalId, paths.wrapperExePath)
  if (processCheck.state === 'running') {
    const err = new Error(`Game ${canonicalId} is currently running; stop it before migrating`)
    err.code = 'GAME_RUNNING'
    throw err
  }
  if (processCheck.state === 'unknown') {
    const err = new Error(`Unable to verify whether ${canonicalId} is stopped: ${processCheck.error || processCheck.reason}`)
    err.code = 'PROCESS_STATE_UNKNOWN'
    throw err
  }

  const prepared = preparePerGameWrapperMigration({
    gameId: canonicalId,
    displayName,
    localDoc,
    wrappersRoot: paths.wrappersRoot,
    shortcutRoot,
    extraWrapperArgs,
    existingBackup,
    route
  })

  if (prepared.already_migrated) {
    return {
      ok: true,
      already_migrated: true,
      game_id: canonicalId,
      backup: prepared.backup,
      next_local_doc: prepared.next_local_doc,
      shortcut_path: prepared.shortcut_path,
      wrapper_exe_path: prepared.wrapper_exe_path
    }
  }

  const previous = fs.existsSync(prepared.shortcut_path)
    ? { shortcut_path: prepared.shortcut_path, ...readShortcutInfo(prepared.shortcut_path) } : null
  await persistBackup(prepared.backup)
  let deployment
  try {
    deployment = route === 'v2'
      ? deployThin(canonicalId, sourceBinDir, collectSameBuildRuntimeFiles(sourceBinDir))
      : deployPerGameWrapper({ gameId: canonicalId, sourceBinDir, wrappersRoot: paths.wrappersRoot })
    writeShortcut({
      shortcutPath: prepared.shortcut_path,
      targetPath: deployment.wrapper_exe_path,
      argumentsText: prepared.args_text,
      workingDirectory: deployment.wrapper_dir,
      description: `VGC per-game Wrapper; game_id=${canonicalId}`
    })
    if (beforeWriteGameLocal) {
      await beforeWriteGameLocal({ backup: prepared.backup, shortcutPath: prepared.shortcut_path, deployment })
    }
    await writeGameLocal(canonicalId, prepared.next_local_doc)
    if (typeof verifyGameLocal === 'function') {
      const verified = await verifyGameLocal(canonicalId, prepared.next_local_doc)
      if (!verified) {
        throw new Error(`GameDB write verification failed for ${canonicalId}`)
      }
    }
  } catch (error) {
    try {
      if (previous?.shortcut_path) {
        writeShortcut({
          shortcutPath: previous.shortcut_path,
          targetPath: previous.TargetPath,
          argumentsText: previous.Arguments || '',
          workingDirectory:
            previous.WorkingDirectory ||
            path.dirname(previous.TargetPath),
          description: previous.Description || '',
          windowStyle: previous.WindowStyle || 7
        })
      } else if (prepared.shortcut_path && fs.existsSync(prepared.shortcut_path)) {
        fs.rmSync(prepared.shortcut_path, { force: true })
      }
    } catch { /* Best-effort shortcut compensation; original backup remains persisted. */ }

    try {
      await writeGameLocal(canonicalId, localDoc)
    } catch { /* Best-effort GameDB compensation; original backup remains persisted. */ }

    try {
      await persistBackup(existingBackup || {
        ...prepared.backup,
        state: 'migrating_failed',
        last_error: error.message,
        failed_utc: new Date().toISOString()
      })
    } catch { /* Preserve prior 'migrating' snapshot if failure update cannot be written. */ }

    throw error
  }

  const finalizedBackup = {
    ...prepared.backup,
    ...(route === 'v2' ? { launcher_sha256: deployment.launcher_sha256 } : {}),
    state: 'migrated',
    migrated_utc: new Date().toISOString(),
    build_fingerprint: deployment.build_fingerprint,
    wrapper_dll_sha256: deployment.wrapper_dll_sha256
  }
  await persistBackup(finalizedBackup)

  return {
    ok: true,
    already_migrated: false,
    game_id: canonicalId,
    backup: finalizedBackup,
    next_local_doc: prepared.next_local_doc,
    shortcut_path: prepared.shortcut_path,
    wrapper_exe_path: deployment.wrapper_exe_path,
    deployment
  }
}

/**
 * Safely upgrades a per-game Wrapper dir, deferring if the game or its Wrapper process is active.
 */
async function upgradePerGameWrapperSafe({ gameId, sourceBinDir, wrappersRoot, isGameRunning = null }) {
  const paths = getPerGameWrapperPaths(wrappersRoot, gameId)
  const canonicalId = paths.canonicalId
  const processCheck = await resolveRunningCheck(isGameRunning, canonicalId, paths.wrapperExePath)
  if (processCheck.state === 'running') {
    return {
      ok: true,
      status: 'deferred',
      deferred: true,
      upgraded: false,
      reason: 'game_running',
      game_id: canonicalId,
      wrapper_exe_path: paths.wrapperExePath
    }
  }
  if (processCheck.state === 'unknown') {
    return {
      ok: true,
      status: 'deferred',
      deferred: true,
      upgraded: false,
      reason: processCheck.reason || 'process_state_unknown',
      error: processCheck.error || null,
      game_id: canonicalId,
      wrapper_exe_path: paths.wrapperExePath
    }
  }

  try {
    const result = upgradePerGameWrapper({ gameId: canonicalId, sourceBinDir, wrappersRoot: paths.wrappersRoot })
    return {
      ok: true,
      status: result.upgraded ? 'upgraded' : 'up_to_date',
      deferred: false,
      ...result
    }
  } catch (error) {
    if (error && (error.code === 'EBUSY' || error.code === 'EPERM' || error.code === 'EACCES')) {
      return {
        ok: true,
        status: 'deferred',
        deferred: true,
        upgraded: false,
        reason: 'wrapper_locked',
        game_id: canonicalId,
        wrapper_exe_path: paths.wrapperExePath
      }
    }
    throw error
  }
}

/**
 * Failure-safe rollback: restores & verifies original launch path and GameDB BEFORE deleting per-game Wrapper dir.
 */
async function rollbackEntryTransaction({
  gameId = null,
  backup,
  writeGameLocal,
  verifyGameLocal = null,
  clearBackup = null,
  isGameRunning = null,
  removePerGameWrapperDir = true
}) {
  if (!backup || typeof backup !== 'object' || !backup.local_doc) {
    throw new Error('Valid backup with local_doc is required for rollback')
  }
  if (typeof writeGameLocal !== 'function') {
    throw new Error('writeGameLocal callback is required for rollback')
  }

  const canonicalId = normalizeGuid(gameId || backup.game_id)
  const wrapperExe = backup.per_game_wrapper_exe || (backup.per_game_wrapper_dir ? path.join(backup.per_game_wrapper_dir, 'VniteGameCache.Wrapper.exe') : '')
  const processCheck = await resolveRunningCheck(isGameRunning, canonicalId, wrapperExe)
  if (processCheck.state === 'running') {
    const err = new Error(`Game ${canonicalId} is currently running; stop it before rolling back`)
    err.code = 'GAME_RUNNING'
    throw err
  }
  if (processCheck.state === 'unknown') {
    const err = new Error(`Unable to verify whether ${canonicalId} is stopped before rollback: ${processCheck.error || processCheck.reason}`)
    err.code = 'PROCESS_STATE_UNKNOWN'
    throw err
  }

  // Step 1: Verify original launch target exists and restore original shortcut BEFORE deleting per-game dir.
  let restoredShortcutPath = null
  if (backup.original_shortcut?.shortcut_path) {
    const targetPath = backup.original_shortcut.TargetPath
    if (!targetPath || !fs.existsSync(targetPath)) {
      throw new Error(`Original shortcut TargetPath does not exist: ${targetPath || '<empty>'}`)
    }
    writeShortcut({
      shortcutPath: backup.original_shortcut.shortcut_path,
      targetPath,
      argumentsText: backup.original_shortcut.Arguments || '',
      workingDirectory: backup.original_shortcut.WorkingDirectory || path.dirname(targetPath),
      description: backup.original_shortcut.Description || '',
      windowStyle: backup.original_shortcut.WindowStyle || 7
    })
    restoredShortcutPath = backup.original_shortcut.shortcut_path
  } else {
    const originalDirectPath = backup.local_doc?.launcher?.fileConfig?.path || backup.local_doc?.path?.gamePath || ''
    if (!originalDirectPath || !fs.existsSync(originalDirectPath)) {
      throw new Error(`Original launch target does not exist: ${originalDirectPath || '<empty>'}`)
    }
  }

  // Step 2: Restore & verify GameDB BEFORE deleting per-game Wrapper dir.
  await writeGameLocal(canonicalId, backup.local_doc)
  if (typeof verifyGameLocal === 'function') {
    const verified = await verifyGameLocal(canonicalId, backup.local_doc)
    if (!verified) {
      throw new Error(`GameDB rollback verification failed for ${canonicalId}`)
    }
  }

  // Step 3: Only after restore is verified, clean up migrated shortcut (if separate) and per-game Wrapper dir.
  if (!backup.original_shortcut?.shortcut_path && backup.migrated_shortcut_path) {
    const origDirect = backup.local_doc?.launcher?.fileConfig?.path || backup.local_doc?.path?.gamePath || ''
    if (
      String(backup.migrated_shortcut_path).toLowerCase() !== String(origDirect).toLowerCase() &&
      fs.existsSync(backup.migrated_shortcut_path)
    ) {
      fs.rmSync(backup.migrated_shortcut_path, { force: true })
    }
  }

  let removedDir = false
  if (removePerGameWrapperDir && backup.route === 'v2') {
    removedDir = removeThin(canonicalId, wrapperExe, backup.launcher_sha256)
  } else if (removePerGameWrapperDir && backup.per_game_wrapper_dir) {
    const dir = assertSafeNonRootPath(backup.per_game_wrapper_dir, 'per_game_wrapper_dir')
    assertNotReparsePoint(dir, 'per_game_wrapper_dir')
    if (fs.existsSync(dir)) {
      const manifestPath = path.join(dir, MANIFEST_FILE_NAME)
      if (!fs.existsSync(manifestPath)) {
        throw new Error(`Refusing to delete directory without ${MANIFEST_FILE_NAME}: ${dir}`)
      }
      fs.rmSync(dir, { recursive: true, force: true })
      removedDir = true
    }
  }

  if (typeof clearBackup === 'function') {
    await clearBackup(canonicalId)
  }

  return {
    ok: true,
    game_id: canonicalId,
    restored_local_doc: cloneJson(backup.local_doc),
    restored_shortcut_path: restoredShortcutPath,
    removed_per_game_wrapper_dir: removedDir
  }
}

/**
 * Migrates one entry to a per-game Wrapper directory + unique monitorPath='file' configuration,
 * returning a reversible backup and the updated Vnite localDoc.
 */
function migrateEntryToPerGameWrapper({
  gameId,
  displayName = '',
  localDoc,
  sourceBinDir,
  wrappersRoot,
  shortcutRoot,
  extraWrapperArgs = ''
}) {
  const canonicalId = normalizeGuid(gameId)
  if (!localDoc || typeof localDoc !== 'object') {
    throw new Error(`localDoc is required for ${canonicalId}`)
  }

  const existingShortcutPath = localDoc?.launcher?.fileConfig?.path || localDoc?.path?.gamePath || ''
  let originalShortcut = null
  if (existingShortcutPath && existingShortcutPath.toLowerCase().endsWith('.lnk') && fs.existsSync(existingShortcutPath)) {
    originalShortcut = {
      shortcut_path: path.resolve(existingShortcutPath),
      ...readShortcutInfo(existingShortcutPath)
    }
  }

  const deployment = deployPerGameWrapper({ gameId: canonicalId, sourceBinDir, wrappersRoot })
  const resolvedShortcutRoot = assertSafeNonRootPath(shortcutRoot, 'shortcutRoot')
  const shortcutPath = originalShortcut?.shortcut_path ||
    path.join(resolvedShortcutRoot, buildPerGameShortcutName(displayName, canonicalId))

  const baseArgs = `--game-id=${canonicalId}`
  const argsText = extraWrapperArgs ? `${baseArgs} ${extraWrapperArgs}`.trim() : baseArgs
  writeShortcut({
    shortcutPath,
    targetPath: deployment.wrapper_exe_path,
    argumentsText: argsText,
    workingDirectory: deployment.wrapper_dir,
    description: `VGC per-game Wrapper; game_id=${canonicalId}`
  })

  const nextLocal = cloneJson(localDoc)
  nextLocal._id = nextLocal._id || canonicalId
  nextLocal.path = {
    ...(nextLocal.path || {}),
    gamePath: shortcutPath,
    savePaths: Array.isArray(nextLocal.path?.savePaths) ? nextLocal.path.savePaths : [],
    screenshotPath: nextLocal.path?.screenshotPath || ''
  }
  nextLocal.launcher = {
    ...(nextLocal.launcher || {}),
    mode: 'file',
    fileConfig: {
      ...(nextLocal.launcher?.fileConfig || {}),
      path: shortcutPath,
      args: [],
      monitorMode: 'file',
      monitorPath: deployment.wrapper_exe_path
    },
    urlConfig: {
      url: '',
      browserPath: '',
      monitorMode: 'process',
      monitorPath: '',
      ...(nextLocal.launcher?.urlConfig || {})
    },
    scriptConfig: {
      ...(nextLocal.launcher?.scriptConfig || {}),
      workingDirectory: deployment.wrapper_dir,
      command: [],
      monitorMode: 'file',
      monitorPath: deployment.wrapper_exe_path
    },
    useMagpie: Boolean(nextLocal.launcher?.useMagpie)
  }

  const backup = {
    schema_version: 1,
    game_id: canonicalId,
    backed_up_utc: new Date().toISOString(),
    local_doc: cloneJson(localDoc),
    original_shortcut: originalShortcut,
    migrated_shortcut_path: shortcutPath,
    per_game_wrapper_dir: deployment.wrapper_dir
  }

  return {
    game_id: canonicalId,
    backup,
    next_local_doc: nextLocal,
    shortcut_path: shortcutPath,
    deployment
  }
}

/**
 * Upgrades an already-migrated per-game Wrapper directory in place (preserving its exact path).
 */
function upgradePerGameWrapper({ gameId, sourceBinDir, wrappersRoot }) {
  const canonicalId = normalizeGuid(gameId)
  const resolvedRoot = assertSafeNonRootPath(wrappersRoot, 'wrappersRoot')
  const targetDir = path.join(resolvedRoot, canonicalId)
  const manifestPath = path.join(targetDir, MANIFEST_FILE_NAME)
  if (!fs.existsSync(manifestPath)) {
    throw new Error(`Per-game wrapper is not deployed at ${targetDir}`)
  }
  const previousManifest = JSON.parse(fs.readFileSync(manifestPath, 'utf8'))
  const deployment = deployPerGameWrapper({ gameId: canonicalId, sourceBinDir, wrappersRoot: resolvedRoot })
  return {
    game_id: canonicalId,
    wrapper_exe_path: deployment.wrapper_exe_path,
    upgraded: previousManifest.build_fingerprint !== deployment.build_fingerprint,
    before_fingerprint: previousManifest.build_fingerprint,
    after_fingerprint: deployment.build_fingerprint,
    before_dll_sha256: previousManifest.wrapper_dll_sha256,
    after_dll_sha256: deployment.wrapper_dll_sha256,
    file_count: deployment.file_count,
    total_bytes: deployment.total_bytes
  }
}

/**
 * Rolls back a migrated entry to its backup localDoc & original .lnk, then safely removes the per-game Wrapper dir.
 */
function rollbackEntryFromPerGameWrapper({ backup, removePerGameWrapperDir = true }) {
  if (!backup || typeof backup !== 'object' || !backup.local_doc) {
    throw new Error('Valid backup with local_doc is required for rollback')
  }
  const canonicalId = normalizeGuid(backup.game_id)

  if (backup.original_shortcut?.shortcut_path) {
    writeShortcut({
      shortcutPath: backup.original_shortcut.shortcut_path,
      targetPath: backup.original_shortcut.TargetPath,
      argumentsText: backup.original_shortcut.Arguments || '',
      workingDirectory: backup.original_shortcut.WorkingDirectory || path.dirname(backup.original_shortcut.TargetPath),
      description: backup.original_shortcut.Description || '',
      windowStyle: backup.original_shortcut.WindowStyle || 7
    })
  } else if (backup.migrated_shortcut_path && fs.existsSync(backup.migrated_shortcut_path)) {
    fs.rmSync(backup.migrated_shortcut_path, { force: true })
  }

  let removedDir = false
  if (removePerGameWrapperDir && backup.per_game_wrapper_dir) {
    const dir = assertSafeNonRootPath(backup.per_game_wrapper_dir, 'per_game_wrapper_dir')
    assertNotReparsePoint(dir, 'per_game_wrapper_dir')
    if (fs.existsSync(dir)) {
      const manifestPath = path.join(dir, MANIFEST_FILE_NAME)
      if (!fs.existsSync(manifestPath)) {
        throw new Error(`Refusing to delete directory without ${MANIFEST_FILE_NAME}: ${dir}`)
      }
      fs.rmSync(dir, { recursive: true, force: true })
      removedDir = true
    }
  }

  return {
    game_id: canonicalId,
    restored_local_doc: cloneJson(backup.local_doc),
    restored_shortcut_path: backup.original_shortcut?.shortcut_path || null,
    removed_per_game_wrapper_dir: removedDir
  }
}

module.exports = {
  MANIFEST_FILE_NAME,
  REQUIRED_RUNTIME_FILES,
  normalizeGuid,
  getPerGameWrapperPaths,
  commandLineMatchesGameId,
  probeWrapperProcessState,
  queryWrapperProcesses,
  isPerGameWrapperProcessRunning,
  buildCanonicalShortcutArgs,
  preparePerGameWrapperMigration,
  collectSameBuildRuntimeFiles,
  deployPerGameWrapper,
  readShortcutInfo,
  writeShortcut,
  migrateEntryToPerGameWrapper,
  migrateEntryTransaction,
  upgradePerGameWrapper,
  upgradePerGameWrapperSafe,
  rollbackEntryFromPerGameWrapper,
  rollbackEntryTransaction
}
