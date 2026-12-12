const path = require('path')
const fs = require('fs')

const { getLocalAppDataRoot } = require('./paths')
const { createTakeoverStats } = require('./adoption')

function writeAdoptDiagnostics(result, reason) {
  const diagnosticsDir = path.join(getLocalAppDataRoot(), 'diagnostics')
  fs.mkdirSync(diagnosticsDir, { recursive: true })
  const adoptedCount = result.adopted_count || 0
  const candidateCount = result.candidate_count || 0
  const remainingCount = result.remaining_count || 0
  const skipped = result.skipped || []
  const status = result.status || deriveAdoptDiagnosticStatus(result, adoptedCount, candidateCount, skipped)
  const document = {
    status,
    reason,
    message: result.reason || result.message || '',
    error: result.error || '',
    timestamp_utc: new Date().toISOString(),
    adopted_count: adoptedCount,
    candidate_count: candidateCount,
    remaining_count: remainingCount,
    roots: result.roots || [],
    candidates: result.candidates || [],
    skipped
  }
  const latestPath = path.join(diagnosticsDir, 'adopt-existing-latest.json')
  const actionablePath = path.join(diagnosticsDir, 'adopt-existing-actionable.json')
  fs.writeFileSync(latestPath, JSON.stringify(document, null, 2), 'utf8')
  if (status === 'needs_action' || status === 'error' || status === 'unavailable') {
    fs.writeFileSync(actionablePath, JSON.stringify(document, null, 2), 'utf8')
  } else {
    fs.rmSync(actionablePath, { force: true })
  }
}

function writeTakeoverResidueDiagnostics(result, reason) {
  const diagnosticsDir = path.join(getLocalAppDataRoot(), 'diagnostics')
  fs.mkdirSync(diagnosticsDir, { recursive: true })
  const document = {
    status: result.status || ((result.residue_count || 0) > 0 ? 'needs_action' : 'ok'),
    reason,
    message: result.message || '',
    error: result.error || '',
    timestamp_utc: new Date().toISOString(),
    residue_count: result.residue_count || 0,
    scanned_count: result.scanned_count || 0,
    normal_managed_count: result.normal_managed_count || 0,
    residues: result.residues || [],
    normal_managed: result.normal_managed || [],
    skipped: result.skipped || []
  }
  const latestPath = path.join(diagnosticsDir, 'takeover-residue-latest.json')
  const actionablePath = path.join(diagnosticsDir, 'takeover-residue-actionable.json')
  fs.writeFileSync(latestPath, JSON.stringify(document, null, 2), 'utf8')
  if (document.status === 'needs_action' || document.status === 'error') {
    fs.writeFileSync(actionablePath, JSON.stringify(document, null, 2), 'utf8')
  } else {
    fs.rmSync(actionablePath, { force: true })
  }
}

function writeTakeoverConsistencyDiagnostics(result, reason) {
  const diagnosticsDir = path.join(getLocalAppDataRoot(), 'diagnostics')
  fs.mkdirSync(diagnosticsDir, { recursive: true })
  const document = {
    status: result.status || 'ok',
    reason,
    message: result.message || '',
    error: result.error || '',
    timestamp_utc: new Date().toISOString(),
    environment: result.environment || {},
    stats: result.stats || createTakeoverStats(),
    rows: result.rows || [],
    adopt: result.adopt || null,
    residue: result.residue || null
  }
  const latestPath = path.join(diagnosticsDir, 'takeover-consistency-latest.json')
  const actionablePath = path.join(diagnosticsDir, 'takeover-consistency-actionable.json')
  fs.writeFileSync(latestPath, JSON.stringify(document, null, 2), 'utf8')
  if (document.status === 'needs_action' || document.status === 'error') {
    fs.writeFileSync(actionablePath, JSON.stringify(document, null, 2), 'utf8')
  } else {
    fs.rmSync(actionablePath, { force: true })
  }
}

function deriveAdoptDiagnosticStatus(result, adoptedCount, candidateCount, skipped) {
  if (result.error) return 'error'
  if (result.reason === 'GameDB is unavailable') return 'unavailable'
  if (result.reason === 'No adopt root is configured') return 'needs_action'
  if (candidateCount > adoptedCount || skipped.length > 0) return 'needs_action'
  return 'ok'
}

function writeVniteSavePathDiagnostics(result) {
  const diagnosticsDir = path.join(getLocalAppDataRoot(), 'diagnostics')
  fs.mkdirSync(diagnosticsDir, { recursive: true })
  fs.writeFileSync(path.join(diagnosticsDir, 'vnite-save-paths-latest.json'), JSON.stringify(result, null, 2), 'utf8')
}

module.exports = {
  writeAdoptDiagnostics,
  writeTakeoverResidueDiagnostics,
  writeTakeoverConsistencyDiagnostics,
  writeVniteSavePathDiagnostics
}
