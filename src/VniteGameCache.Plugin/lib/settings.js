const path = require('path')
const fs = require('fs')

const { getLocalAppDataRoot } = require('./paths')

function normalizeLaunchMode(value) {
  return value === 'TranslationPreferred' || value === 'MTool' ? value : 'Direct'
}

function getMaintenanceModePath() {
  return path.join(getLocalAppDataRoot(), 'config', 'maintenance-mode.json')
}

function isMaintenanceModeEnabled() {
  try {
    const maintenancePath = getMaintenanceModePath()
    if (!fs.existsSync(maintenancePath)) return false
    const state = JSON.parse(fs.readFileSync(maintenancePath, 'utf8'))
    return Boolean(state?.enabled)
  } catch {
    return true
  }
}

module.exports = { isMaintenanceModeEnabled, normalizeLaunchMode }
