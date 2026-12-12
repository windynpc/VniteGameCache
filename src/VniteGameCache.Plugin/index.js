const { activate, deactivate } = require('./lib/activation')
const { cachePreparationCover, recoverStoppedRuntimeSession } = require('./lib/game-events')
const { getLocalAppDataRoot, writeCommandResult } = require('./lib/paths')
const { getPerGameWrappersRoot, isPerGameWrapperManagedLocalDoc } = require('./lib/wrapper-identity')
const {
  getPerGameWrapperStatus,
  migrateSingleEntryToPerGameWrapper,
  upgradeSingleEntryPerGameWrapper,
  rollbackSingleEntryFromPerGameWrapper
} = require('./lib/migration')
const { applyPendingPerGameWrapperUpgrade, processPendingPerGameWrapperUpgrades } = require('./lib/upgrades')
const { migrateLaunchRoutes } = require('./lib/adoption')
const { inspectVgcShortcut } = require('./lib/shortcut-inspection')
const { trimLogs, appendLog, maximumLogTotalBytes } = require('./lib/logs')
const { detectExecutableInDirectory, scoreExecutableCandidate } = require('./lib/executables')
const {
  resolveAdoptLaunchSource,
  isWrapperManagedLocalDocComplete,
  isInternalGameSnapshotCurrent
} = require('./lib/launch-source')
const { findVgcTakeoverEvidence, valueLooksVgcTakeover } = require('./lib/takeover-evidence')
const { createClearedTakeoverLocalDoc, selectClearTakeoverTargets } = require('./lib/detach')
const { isGameLocalWriteVerified } = require('./lib/game-writes')
const { sanitizeShortcutFileName } = require('./lib/shortcuts')
const { mapAdoptSkipToConsistencyStatus } = require('./lib/environment')
const { buildLaunchArguments, parseLaunchArguments, normalizeLaunchGameId } = require('./lib/arguments')
const { archiveDiscoveryCandidates, isAutomaticArchiveExecutable } = require('./lib/automation')

module.exports = {
  activate,
  deactivate,
  __test: {
    cachePreparationCover,
    recoverStoppedRuntimeSession,
    getLocalAppDataRoot,
    getPerGameWrappersRoot,
    isPerGameWrapperManagedLocalDoc,
    getPerGameWrapperStatus,
    migrateSingleEntryToPerGameWrapper,
    upgradeSingleEntryPerGameWrapper,
    rollbackSingleEntryFromPerGameWrapper,
    applyPendingPerGameWrapperUpgrade,
    processPendingPerGameWrapperUpgrades,
    migrateLaunchRoutes,
    inspectVgcShortcut,
    writeCommandResult,
    trimLogs,
    appendLog,
    maximumLogTotalBytes,
    detectExecutableInDirectory,
    scoreExecutableCandidate,
    resolveAdoptLaunchSource,
    findVgcTakeoverEvidence,
    valueLooksVgcTakeover,
    createClearedTakeoverLocalDoc,
    selectClearTakeoverTargets,
    isWrapperManagedLocalDocComplete,
    isInternalGameSnapshotCurrent,
    isGameLocalWriteVerified,
    sanitizeShortcutFileName,
    mapAdoptSkipToConsistencyStatus,
    buildLaunchArguments,
    parseLaunchArguments,
    normalizeLaunchGameId,
    archiveDiscoveryCandidates,
    isAutomaticArchiveExecutable
  }
}
