const path = require('path')
const fs = require('fs')

const { getLocalAppDataRoot } = require('./paths')
const { managedLauncherPresetId } = require('./state')
const { log } = require('./logs')

async function registerToolboxShortcuts(api) {
  const enabled = await api.PluginDB.getValue('registerToolboxShortcuts', true)
  if (!enabled || !api.ConfigDB || typeof api.ConfigDB.getConfigLocalValue !== 'function') {
    return
  }

  const explorerPath = path.join(process.env.SystemRoot || 'C:\\Windows', 'explorer.exe')
  const controlPanelPath = await resolveControlPanelPath(api)
  const cacheRoot = await api.PluginDB.getValue('defaultCacheRoot', '')
  const logRoot = path.join(getLocalAppDataRoot(), 'logs')
  const projectRoot = path.resolve(path.dirname(__dirname), '..', '..', '..')
  const shortcuts = {
    'vgc-control-panel': controlPanelPath ? createExecutableTool('VGC 控制台', controlPanelPath) : null,
    'vgc-adopt-panel': controlPanelPath ? createExecutableTool('VGC 批量接管', controlPanelPath, '--adopt') : null,
    'vgc-cleanup-panel': controlPanelPath ? createExecutableTool('VGC 清理建议', controlPanelPath, '--cleanup') : null,
    'vgc-cache-root': cacheRoot ? createExplorerTool('VGC 缓存目录', explorerPath, cacheRoot) : null,
    'vgc-log-root': createExplorerTool('VGC 日志目录', explorerPath, logRoot),
    'vgc-project-root': fs.existsSync(projectRoot) ? createExplorerTool('VGC 项目目录', explorerPath, projectRoot) : null
  }

  const existingTools = (await api.ConfigDB.getConfigLocalValue('toolbox.tools')) || {}
  const nextTools = { ...existingTools }
  for (const [toolId, tool] of Object.entries(shortcuts)) {
    if (!tool) continue
    const existing = nextTools[toolId]
    nextTools[toolId] = existing?.path || existing?.args || existing?.workingDirectory
      ? existing
      : tool
  }
  await api.ConfigDB.setConfigLocalValue('toolbox.tools', nextTools)
  await api.ConfigDB.setConfigValue('appearances.sidebar.showToolbox', true)
  await api.PluginDB.setValue('lastToolboxShortcutRegistration', {
    registered_ids: Object.keys(shortcuts).filter((key) => shortcuts[key]),
    timestamp_utc: new Date().toISOString()
  })
}

async function registerManagedLauncherPreset(api) {
  const configDb = api.ConfigDB
  if (!configDb || typeof configDb.getConfigLocalValue !== 'function' || typeof configDb.setConfigLocalValue !== 'function') return

  try {
    const presets = await configDb.getConfigLocalValue('game.launcher.presets')
    if (!Array.isArray(presets)) return
    if (presets.some((preset) => preset?.id === managedLauncherPresetId)) {
      await log('managed_launcher_preset_present', { preset_id: managedLauncherPresetId })
      return
    }

    await configDb.setConfigLocalValue('game.launcher.presets', [...presets, {
      id: managedLauncherPresetId,
      name: 'VGC 接管入口（仅已接管游戏）',
      mode: 'file',
      path: '${vnite.gamePath}',
      monitorMode: 'process',
      monitorPath: 'VniteGameCache.Wrapper'
    }])
    const savedPresets = await configDb.getConfigLocalValue('game.launcher.presets')
    if (!Array.isArray(savedPresets) || !savedPresets.some((preset) => preset?.id === managedLauncherPresetId)) {
      throw new Error('Vnite launcher preset readback failed')
    }
    await log('managed_launcher_preset_registered', { preset_id: managedLauncherPresetId })
  } catch (error) {
    await log('managed_launcher_preset_registration_failed', { message: error.message })
  }
}

function createExplorerTool(name, explorerPath, targetPath) {
  return {
    name,
    path: explorerPath,
    args: quoteToolboxArg(targetPath),
    workingDirectory: path.dirname(explorerPath)
  }
}

function createExecutableTool(name, executablePath, args = '') {
  return {
    name,
    path: executablePath,
    args,
    workingDirectory: path.dirname(executablePath)
  }
}

async function resolveControlPanelPath(api) {
  const configured = await api.PluginDB.getValue('controlPanelPath', '')
  if (configured && fs.existsSync(configured)) {
    return configured
  }

  const agentPath = await api.PluginDB.getValue('agentStubPath', '')
  if (agentPath) {
    const sibling = path.join(path.dirname(agentPath), 'VniteGameCache.ControlPanel.exe')
    if (fs.existsSync(sibling)) {
      return sibling
    }
  }

  const distCandidate = path.resolve(path.dirname(__dirname), '..', '..', 'bin', 'VniteGameCache.ControlPanel.exe')
  if (fs.existsSync(distCandidate)) {
    return distCandidate
  }

  return ''
}

function quoteToolboxArg(value) {
  return `"${String(value).replace(/"/g, '\\"')}"`
}

module.exports = { registerToolboxShortcuts, registerManagedLauncherPreset }
