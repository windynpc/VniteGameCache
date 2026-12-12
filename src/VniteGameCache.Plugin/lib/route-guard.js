const state = require('./state')

// Block new writes synchronously while a restore owns the editor. Persist the pause across restarts.
function guardRouteWrite(operation, writes = () => true) {
  return async (...args) => {
    if (!writes(...args)) return operation(...args)
    if (state.restoring) throw Error('还原任务正在执行')
    state.routeWrites = (state.routeWrites || 0) + 1
    try {
      if (await state.apiRef?.PluginDB?.getValue?.('restorePaused', false)) throw Error('接管已暂停，请先恢复上次接管状态')
      return await operation(...args)
    } finally {
      state.routeWrites--
    }
  }
}

module.exports = { guardRouteWrite }
