const path = require('path')
const pluginState = require('./state')

const { pluginId } = require('./state')
const { getWrapperProcessName } = require('./routes')
const { ensureWrapperShortcut } = require('./shortcuts')

async function writeGameLocalValue(gameDb, gameId, key, value, existingLocal) {
  if (typeof gameDb.setGameLocalValue === 'function') {
    await gameDb.setGameLocalValue(gameId, key, value)
    return
  }
  if (typeof gameDb.setGameLocal !== 'function') {
    throw new Error('GameDB cannot write game local values')
  }
  const nextLocal = structuredCloneSafe(existingLocal || {})
  setValueByPath(nextLocal, key, value)
  await gameDb.setGameLocal(gameId, nextLocal)
}

async function readGameValue(gameDb, gameId, key) {
  if (typeof gameDb.getGameValue === 'function') {
    return await gameDb.getGameValue(gameId, key)
  }
  if (typeof gameDb.getGame !== 'function') return undefined
  const doc = await gameDb.getGame(gameId)
  return getValueByPath(doc, key)
}

function getValueByPath(value, key) {
  return String(key || '')
    .split('.')
    .filter(Boolean)
    .reduce((current, part) => current?.[part], value)
}

function setValueByPath(target, key, value) {
  const parts = String(key || '').split('.').filter(Boolean)
  if (parts.length === 0) return
  let current = target
  for (const part of parts.slice(0, -1)) {
    if (!current[part] || typeof current[part] !== 'object') {
      current[part] = {}
    }
    current = current[part]
  }
  current[parts[parts.length - 1]] = value
}

function structuredCloneSafe(value) {
  if (typeof structuredClone === 'function') return structuredClone(value)
  return JSON.parse(JSON.stringify(value || {}))
}

function normalizeUserPath(value) {
  if (!value) return ''
  try {
    return path.resolve(String(value)).replace(/[\\/]+$/, '')
  } catch {
    return String(value).trim().replace(/[\\/]+$/, '')
  }
}

async function getVisibilityConfig(configDb) {
  if (!configDb || typeof configDb.getConfigValue !== 'function') {
    return { available: false }
  }
  return {
    available: true,
    selected_group: await configDb.getConfigValue('game.gameList.selectedGroup'),
    show_all_games_in_group: await configDb.getConfigValue('game.gameList.showAllGamesInGroup'),
    local_game_filter_mode: await configDb.getConfigValue('appearances.localGameFilterMode'),
    nsfw_filter_mode: await configDb.getConfigValue('appearances.nsfwFilterMode'),
    custom_visibility_filter_enabled: await configDb.getConfigValue('appearances.customVisibilityFilter.enabled'),
    excluded_path_prefixes: await configDb.getConfigValue('appearances.customVisibilityFilter.excludedPathPrefixes'),
    excluded_game_names: await configDb.getConfigValue('appearances.customVisibilityFilter.excludedGameNames')
  }
}

function emitGameAdded(gameId, gameDoc) {
  if (!pluginState.apiRef?.eventBus || typeof pluginState.apiRef.eventBus.emit !== 'function') return
  pluginState.apiRef.eventBus.emit(
    'game:added',
    {
      gameId,
      name: gameDoc?.metadata?.name || gameId,
      dataSource: pluginId,
      metadata: gameDoc?.metadata || {}
    },
    { source: pluginId }
  )
}

function createVniteGameDoc(game) {
  const title = game.display_name || path.basename(game.source_root)
  return {
    _id: game.game_id,
    metadata: {
      name: title,
      originalName: '',
      sortName: title,
      releaseDate: '',
      description: '',
      developers: [],
      publishers: [],
      platforms: [],
      genres: [],
      tags: [],
      relatedSites: [],
      steamId: '',
      vndbId: '',
      igdbId: '',
      ymgalId: '',
      extra: [
        { key: 'managed_by_vnite_game_cache', value: ['true'] },
        { key: 'vgc_internal_game_id', value: [game.game_id] }
      ]
    },
    record: {
      addDate: new Date().toISOString(),
      lastRunDate: '',
      score: -1,
      playTime: 0,
      playStatus: 'unplayed',
      hideFromRecentGames: false,
      timers: [],
      dailyPlayTimes: [],
      storageSize: -1
    },
    save: {
      saveList: {},
      maxBackups: 7,
      autoRestoreSave: false
    },
    memory: {
      memoryList: {}
    },
    apperance: {
      logo: {
        position: { x: 1.5, y: 35 },
        size: 100,
        visible: true
      },
      nsfw: false
    }
  }
}

function createSourceGameLocalDoc(game) {
  const gameRoot = game.archive_path ? game.cache_root : game.source_root
  return {
    _id: game.game_id,
    path: {
      gamePath: game.executable_path,
      savePaths: [],
      screenshotPath: ''
    },
    launcher: {
      mode: 'file',
      fileConfig: {
        path: game.executable_path,
        args: [],
        monitorMode: 'file',
        monitorPath: game.executable_path
      },
      urlConfig: {
        url: '',
        browserPath: '',
        monitorMode: 'process',
        monitorPath: ''
      },
      scriptConfig: {
        workingDirectory: gameRoot,
        command: [],
        monitorMode: 'file',
        monitorPath: game.executable_path
      },
      useMagpie: false
    },
    utils: {
      markPath: gameRoot,
      rootPath: gameRoot
    }
  }
}

async function createWrapperManagedGameLocalDoc(game, wrapperPath, existingLocal = null) {
  const wrapperDirectory = path.dirname(wrapperPath)
  const monitorProcessName = getWrapperProcessName(wrapperPath)
  const shortcutPath = await ensureWrapperShortcut(game, wrapperPath)
  const nextLocal = structuredCloneSafe(existingLocal || createSourceGameLocalDoc(game))
  nextLocal._id = game.game_id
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
      monitorMode: 'process',
      monitorPath: monitorProcessName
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
      workingDirectory: wrapperDirectory,
      command: [],
      monitorMode: 'process',
      monitorPath: monitorProcessName
    },
    useMagpie: Boolean(nextLocal.launcher?.useMagpie)
  }
  nextLocal.utils = {
    ...(nextLocal.utils || {}),
    markPath: game.archive_path ? game.cache_root : game.source_root,
    rootPath: game.archive_path ? game.cache_root : game.source_root
  }
  return nextLocal
}

async function safeGetGameLocal(gameDb, gameId) {
  if (typeof gameDb.getGameLocal !== 'function') return null
  try {
    return await gameDb.getGameLocal(gameId)
  } catch {
    return null
  }
}

function isManagedGame(gameDoc) {
  const extra = gameDoc?.metadata?.extra
  return Array.isArray(extra) && extra.some((item) =>
    item?.key === 'managed_by_vnite_game_cache' &&
    Array.isArray(item.value) &&
    item.value.includes('true'))
}

module.exports = {
  isManagedGame,
  createVniteGameDoc,
  safeGetGameLocal,
  createSourceGameLocalDoc,
  createWrapperManagedGameLocalDoc,
  emitGameAdded,
  getVisibilityConfig,
  readGameValue,
  getValueByPath,
  normalizeUserPath,
  writeGameLocalValue,
  structuredCloneSafe
}
