const fs = require('fs')
const path = require('path')
const crypto = require('crypto')
const { getLocalAppDataRoot } = require('./paths')

const hash = file => crypto.createHash('sha256').update(fs.readFileSync(file)).digest('hex')
const name = 'VGC.Launcher.exe'

function checked(target, folder) {
  const stat = fs.lstatSync(target)
  if (stat.isSymbolicLink() || !(folder ? stat.isDirectory() : stat.isFile())) throw Error('Invalid runtime path')
  return target
}

function directory(parent, child) {
  const target = path.join(checked(parent, true), child)
  if (!fs.existsSync(target)) fs.mkdirSync(target)
  return checked(target, true)
}

function thinPath(id, root = getLocalAppDataRoot()) {
  if (!/^[a-f0-9]{8}-(?:[a-f0-9]{4}-){3}[a-f0-9]{12}$/.test(id) || !/[1-9a-f]/.test(id)) throw Error('Invalid game ID')
  return path.join(root, 'launchers-v2', id, name)
}

function readBuild(root = getLocalAppDataRoot()) {
  const raw = fs.readFileSync(checked(path.join(root, 'runtime', 'current.json'), false), 'ascii')
  const build = JSON.parse(raw).build
  if (!/^[a-f0-9]{64}$/.test(build) || raw !== JSON.stringify({ build })) throw Error('Invalid runtime pointer')
  return build
}

function publishRuntime(source, files, root = getLocalAppDataRoot()) {
  if (!fs.existsSync(root)) fs.mkdirSync(root, { recursive: true })
  const runtime = directory(root, 'runtime')
  const releases = directory(runtime, 'releases')
  const entries = files.map(file => {
    const rel = file.relative_path
    if (path.resolve(source, rel) !== file.source_path || rel.split('/').some(p => !p || p === '.' || p === '..') ||
        !file.source_path.startsWith(path.resolve(source) + path.sep)) throw Error('Unexpected runtime member')
    return { rel, source: file.source_path, sha: hash(checked(file.source_path, false)) }
  })
  const fingerprint = entries.map(e => e.rel + ':' + e.sha).join('\n')
  const build = crypto.createHash('sha256').update(fingerprint).digest('hex')
  const dest = path.join(releases, build)
  const stage = path.join(releases, '.stage-' + crypto.randomUUID())
  const pointer = path.join(runtime, 'current.json')
  const temp = pointer + '.' + crypto.randomUUID()
  try {
    const exists = fs.existsSync(dest)
    if (exists) checked(dest, true)
    else fs.mkdirSync(stage)
    for (const entry of entries) {
      const parts = entry.rel.split('/')
      const file = parts.pop()
      const folder = parts.reduce((p, child) => exists ? checked(path.join(p, child), true) : directory(p, child), exists ? dest : stage)
      const target = path.join(folder, file)
      if (!exists) fs.copyFileSync(entry.source, target, fs.constants.COPYFILE_EXCL)
      if (hash(checked(target, false)) !== entry.sha) throw Error('Runtime checksum mismatch')
    }
    if (!exists) fs.renameSync(stage, dest)
    if (fs.existsSync(pointer)) checked(pointer, false)
    fs.writeFileSync(temp, JSON.stringify({ build }), { flag: 'wx' })
    fs.renameSync(temp, pointer)
    if (readBuild(root) !== build) throw Error('Runtime pointer verification failed')
    return { build_fingerprint: build, wrapper_dll_sha256: entries.find(e => e.rel === 'VniteGameCache.Wrapper.dll').sha }
  } finally {
    fs.rmSync(temp, { force: true })
    fs.rmSync(stage, { force: true, recursive: true })
  }
}

function deployThin(id, source, files, root = getLocalAppDataRoot()) {
  const exe = thinPath(id, root)
  if (!fs.existsSync(root)) fs.mkdirSync(root, { recursive: true })
  const folder = directory(directory(root, 'launchers-v2'), id)
  const original = checked(path.join(source, name), false)
  const sha = hash(original)
  if (fs.readdirSync(folder).some(item => item !== name)) throw Error('Unexpected launcher directory contents')
  if (!fs.existsSync(exe)) fs.copyFileSync(original, exe, fs.constants.COPYFILE_EXCL)
  if (hash(checked(exe, false)) !== sha) throw Error('Launcher checksum mismatch')
  // Migrating a second game must not silently change an already selected runtime.
  const pointer = path.join(root, 'runtime', 'current.json')
  if (!fs.existsSync(pointer)) publishRuntime(source, files, root)
  const build = readBuild(root)
  const release = checked(path.join(root, 'runtime', 'releases', build), true)
  const members = require('../per-game-wrapper-migration').collectSameBuildRuntimeFiles(release)
  const fingerprint = members.map(f => f.relative_path + ':' + hash(f.source_path)).join('\n')
  if (crypto.createHash('sha256').update(fingerprint).digest('hex') !== build) throw Error('Active release modified')
  return { wrapper_dir: folder, wrapper_exe_path: exe, build_fingerprint: build,
    launcher_sha256: sha, wrapper_dll_sha256: hash(path.join(release, 'VniteGameCache.Wrapper.dll')) }
}

function removeThin(id, exe, expected, root = getLocalAppDataRoot()) {
  if (thinPath(id, root) !== exe || !fs.existsSync(exe)) return false
  checked(path.dirname(path.dirname(exe)), true)
  checked(path.dirname(exe), true)
  if (hash(checked(exe, false)) !== expected || fs.readdirSync(path.dirname(exe)).length !== 1) return false
  fs.unlinkSync(exe)
  fs.rmdirSync(path.dirname(exe))
  return true
}

module.exports = { thinPath, readBuild, publishRuntime, deployThin, removeThin }
