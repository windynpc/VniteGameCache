const state = require('./state')
const { runPlan } = require('./restore-plan')
const { probeWrapperProcessState, queryWrapperProcesses } = require('../per-game-wrapper-migration')

async function restore(request) {
  if (state.autoAdoptRunning || state.routeWrites || !state.apiRef) throw Error('接管或还原任务正在进行')
  state.autoAdoptRunning = true
  state.restoring = true
  try {
    const { GameDB, PluginDB } = state.apiRef
    const running = new Set((await require('./game-events').listRuntimeSessions()).map(s => s.game_id))
    let processes
    try { processes = queryWrapperProcesses() } catch { processes = null }
    const active = state.activeRunningGameIds
    return await runPlan({ GameDB, PluginDB, active, validateRoute }, request, (gameId, wrapperExePath, fresh) => {
      if (active.has(gameId) || running.has(gameId)) return 'running'
      return probeWrapperProcessState({ gameId, wrapperExePath,
        queryProcesses: fresh ? queryWrapperProcesses : () => processes }).state
    })
  } finally {
    state.restoring = false
    state.autoAdoptRunning = false
  }
}

async function validateRoute(row, direction) {
  const fs = require('fs')
  const { readShortcutInfo } = require('../per-game-wrapper-migration')
  const { parseLaunchArguments } = require('./arguments')
  const exists = async value => (await fs.promises.stat(value)).isFile()
  if (direction === 'restore' && !await exists(row.after[2])) return false
  const shortcut = readShortcutInfo(row.before[2])
  const exe = row.before[4] === 'file' ? row.before[5] : await state.apiRef.PluginDB.getValue('wrapperLauncherPath', '')
  return !!exe && shortcut.TargetPath.toLowerCase() === exe.toLowerCase() &&
    parseLaunchArguments(shortcut.Arguments).game_id === row.id && await exists(exe)
}

module.exports = { restore }
