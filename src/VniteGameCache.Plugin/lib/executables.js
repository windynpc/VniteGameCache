const fs = require('fs')
const path = require('path')

function detectExecutableInDirectory(sourceRoot, gameName = '') {
  const rootEntries = readDirectoryEntries(sourceRoot)
  if (!rootEntries) {
    return { reason: 'read_failed:unable_to_read_directory', candidates: [] }
  }

  const candidates = enumerateExecutableCandidates(sourceRoot, 1)
    .map((candidate) => {
      const entries = candidate.depth === 0 ? rootEntries : readDirectoryEntries(candidate.directory) || []
      const rootProfile = buildExecutableRootProfile(candidate.directory, entries, gameName)
      const score = scoreExecutableCandidate(candidate.fileName, rootProfile) - candidate.depth * 5
      return {
        name: candidate.relativePath,
        path: candidate.path,
        score,
        engine: rootProfile.engine
      }
    })
    .filter((candidate) => candidate.score > 0)
    .sort((left, right) => right.score - left.score || left.name.localeCompare(right.name))

  if (candidates.length === 0) {
    return { reason: 'no_safe_executable_candidate', candidates: [] }
  }

  const best = candidates[0]
  const second = candidates[1]
  if (candidates.length === 1) {
    return {
      executable_path: best.path,
      candidates
    }
  }
  if (best.score < 60) {
    return { reason: 'low_confidence_executable_candidate', candidates }
  }
  if (second && best.score < 90 && best.score - second.score < 20) {
    return { reason: 'ambiguous_executable_candidates', candidates }
  }

  return {
    executable_path: best.path,
    candidates
  }
}

function readDirectoryEntries(directoryPath) {
  try {
    return fs.readdirSync(directoryPath, { withFileTypes: true })
  } catch {
    return null
  }
}

function enumerateExecutableCandidates(sourceRoot, maxDepth = 1) {
  const candidates = []
  const pending = [{ directory: sourceRoot, depth: 0 }]
  while (pending.length > 0) {
    const current = pending.shift()
    const entries = readDirectoryEntries(current.directory)
    if (!entries) continue
    for (const entry of entries) {
      const fullPath = path.join(current.directory, entry.name)
      if (entry.isFile() && entry.name.toLowerCase().endsWith('.exe')) {
        candidates.push({
          fileName: entry.name,
          path: fullPath,
          directory: current.directory,
          relativePath: path.relative(sourceRoot, fullPath) || entry.name,
          depth: current.depth
        })
      }
    }
    if (current.depth >= maxDepth) continue
    for (const entry of entries) {
      if (!entry.isDirectory() || shouldSkipExecutableScanDirectory(entry.name)) continue
      pending.push({ directory: path.join(current.directory, entry.name), depth: current.depth + 1 })
    }
  }
  return candidates
}

function shouldSkipExecutableScanDirectory(name) {
  return new Set([
    'save', 'saves', 'savedata', 'userdata', 'screenshots', 'screenshot',
    'mod', 'mods', 'plugin', 'plugins', 'redist', 'redistributable', 'runtime',
    'www', 'node_modules', 'locales', 'swiftshader', 'renpy', 'lib',
    'mtooldata', 'mtoolscripts', 'mcenter', 'quarantine', 'staging',
    'tool', 'tools', 'directx', 'locale.emulator.2.4.1.0', 'locale emulator',
    'backup', 'backups', 'bak', '備份', '备份', '漢化備份', '汉化备份'
  ]).has(String(name || '').toLowerCase())
}

function buildExecutableRootProfile(sourceRoot, entries, gameName = '') {
  const names = new Set(entries.map((entry) => entry.name.toLowerCase()))
  const directories = new Set(entries.filter((entry) => entry.isDirectory()).map((entry) => entry.name.toLowerCase()))
  const files = new Set(entries.filter((entry) => entry.isFile()).map((entry) => entry.name.toLowerCase()))
  const folderName = path.basename(sourceRoot)
  return {
    folderName,
    normalizedFolderName: normalizeCandidateText(folderName),
    normalizedGameName: normalizeCandidateText(gameName),
    engine: detectEngineProfile(names, directories, files)
  }
}

function detectEngineProfile(names, directories, files) {
  if (directories.has('www') && (files.has('package.json') || files.has('nw.dll'))) return 'NWjs'
  if (directories.has('www') || [...files].some((name) => name.endsWith('.rvproj2') || name.endsWith('.rpgproject'))) return 'RPGMaker'
  if ([...directories].some((name) => name.endsWith('_data')) && (files.has('unityplayer.dll') || files.has('gameassembly.dll'))) return 'Unity'
  if (directories.has('renpy') || directories.has('lib') && [...files].some((name) => name.endsWith('.py') || name.endsWith('.rpy'))) return 'RenPy'
  if (files.has('krkr.eXe'.toLowerCase()) || files.has('xp3filter.tpm') || [...files].some((name) => name.endsWith('.xp3'))) return 'KirikiroidKiriki'
  if ((directories.has('data') && directories.has('image')) || files.has('config.tjs')) return 'Kirikiri'
  if (files.has('arc.nsa') || files.has('nscript.dat') || files.has('0.txt')) return 'NScripter'
  if (files.has('rio.ini') || files.has('malie.ini')) return 'Malie'
  if ([...files].some((name) => name.endsWith('.pac') || name.endsWith('.ypf'))) return 'GalgameArchive'
  return 'Unknown'
}

function scoreExecutableCandidate(fileName, rootProfile) {
  const name = fileName.toLowerCase()
  const baseName = path.basename(name, '.exe')
  const normalizedBaseName = normalizeCandidateText(baseName)
  if (isAuxiliaryExecutableName(name)) return -100
  if (isTranslationExecutableName(name)) return 130
  if (name === 'game_cn.exe') return 130
  if (rootProfile.normalizedGameName && normalizedBaseName === rootProfile.normalizedGameName) return 115
  if (baseName === rootProfile.folderName.toLowerCase()) return 110
  if (normalizedBaseName && normalizedBaseName === rootProfile.normalizedFolderName) return 110
  if (name === 'game.exe') return 105
  if (rootProfile.engine === 'Unity' && name === 'unitycrashhandler64.exe') return -100
  if (rootProfile.engine === 'NWjs' && (name === 'nw.exe' || name === 'nwjs.exe')) return 85
  if (rootProfile.engine === 'RenPy' && !baseName.includes('crash') && !baseName.includes('update')) return 75
  if ((rootProfile.engine === 'Kirikiri' || rootProfile.engine === 'KirikiroidKiriki') && (baseName === 'krkr' || baseName === 'kirikiri')) return 70
  if (rootProfile.normalizedGameName && normalizedBaseName.length >= 4 && normalizedTextSimilarity(normalizedBaseName, rootProfile.normalizedGameName) >= 0.82) return 92
  if (normalizedBaseName && rootProfile.normalizedFolderName.includes(normalizedBaseName) && normalizedBaseName.length >= 4) return 82
  if (normalizedBaseName && normalizedBaseName.length >= 4 && normalizedTextSimilarity(normalizedBaseName, rootProfile.normalizedFolderName) >= 0.72) return 78
  if (baseName.includes('game')) return 65
  if (baseName.includes('launcher') || baseName.includes('start') || baseName.includes('play')) return 50
  return name.endsWith('.exe') ? 35 : 10
}

function isTranslationExecutableName(name) {
  const value = String(name || '').toLowerCase()
  return /(^|[_\-\s.])(cn|chs|sc|zh|zh-cn|zh_cn|zhcn|ai|gpt|claude|deepseek|galtransl|sugoi|sakura)([_\-\s.]|$|\d)/i.test(value) ||
    /中文|简中|簡中|汉化|漢化|简体|簡体|官方中文|机翻|翻译|翻譯/.test(value)
}

function isAuxiliaryExecutableName(name) {
  const value = String(name || '').toLowerCase()
  return /^(unins|uninst|uninstall|setup|install|config|setting|settings|unitycrashhandler|crashreport|notification_helper|helper|tool|update|patch|register|reg|repair|redist|vcredist|dxsetup|language|locale|manual|leproc|legui|leinstaller|mtool|chromedriver|nwjc|payload|krkrextract|xp3_upk|syscfg|sdacti)/i.test(value) ||
    /(config|setting|settings|crash|helper|updater|update|patcher|patch|check|install|inst|uninstall|readme|manual|launcher_config|破損チェック|ファイル破損チェック|エンジン設定|セーブファイル設定)\d*\.exe$/i.test(value) ||
    /ファイル破損チェック|破損チェック|エンジン設定|セーブファイル設定|directx|redist|redistributable|locale[._ -]?emulator/.test(value)
}

function normalizeCandidateText(value) {
  return String(value || '')
    .normalize('NFKC')
    .toLowerCase()
    .replace(/\[[^\]]*\]|\([^)]*\)|（[^）]*）|【[^】]*】/g, '')
    .replace(/ver(?:sion)?\.?\s*\d+(?:\.\d+)*/gi, '')
    .replace(/v\d+(?:\.\d+)*/gi, '')
    .replace(/製品版|体验版|体験版|trial|demo|chs|cht|cn|jp|en|汉化|漢化|中文|简体|繁体|官方|补丁|patch/gi, '')
    .replace(/[^a-z0-9\u3040-\u30ff\u3400-\u9fff]+/g, '')
}

function normalizedTextSimilarity(left, right) {
  if (!left || !right) return 0
  if (left === right) return 1
  const shorter = left.length <= right.length ? left : right
  const longer = left.length > right.length ? left : right
  let matched = 0
  for (const char of new Set(shorter.split(''))) {
    if (longer.includes(char)) matched++
  }
  return matched / Math.max(1, new Set(shorter.split('')).size)
}

module.exports = { detectExecutableInDirectory, scoreExecutableCandidate }
